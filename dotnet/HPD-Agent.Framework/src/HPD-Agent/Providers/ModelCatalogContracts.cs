using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HPD.Agent.Providers;

/// <summary>
/// Describes models: their limits, capabilities, pricing, and lifecycle. The client of the
/// <see cref="ProviderClientFamily.ModelCatalog"/> family.
/// </summary>
/// <remarks>
/// A cross-provider catalog answers for every provider it maps. A provider-native client is bound to one connection
/// and answers for that connection only; it returns null for a <see cref="ModelKey"/> that is not its own.
/// A client never invents a value it does not have: an unknown field is null.
/// </remarks>
public interface IModelCatalogClient
{
    /// <summary>Describes one model, or returns null when this catalog does not know it.</summary>
    /// <param name="model">The model, named by HPD provider and backend keys.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default);

    /// <summary>Lists the models this catalog knows that match <paramref name="query"/>.</summary>
    /// <param name="query">The filter; an empty query lists every model.</param>
    /// <param name="cancellationToken">Cancels the listing.</param>
    IAsyncEnumerable<ModelDescriptor> ListModelsAsync(ModelQuery query, CancellationToken cancellationToken = default);
}

/// <summary>Names a model by HPD provider key, backend key, and the provider's model name.</summary>
/// <param name="ProviderKey">The HPD provider key, such as <c>openai</c>.</param>
/// <param name="BackendKey">The HPD backend key, such as <c>default</c> or <c>codex</c>.</param>
/// <param name="ModelName">The model name the provider accepts.</param>
public sealed record ModelKey(string ProviderKey, string BackendKey, string ModelName)
{
    /// <inheritdoc />
    public override string ToString() => $"{ProviderKey}/{BackendKey}/{ModelName}";
}

/// <summary>Filters a model listing. Every set member must match.</summary>
public sealed record ModelQuery
{
    /// <summary>Gets the HPD provider key to list, or null for every provider the catalog knows.</summary>
    public string? ProviderKey { get; init; }

    /// <summary>Gets the HPD backend key to list, or null for every backend.</summary>
    public string? BackendKey { get; init; }

    /// <summary>Gets text that a model's name or display name must contain, ignoring case, or null for no search.</summary>
    public string? Search { get; init; }

    /// <summary>Gets the capabilities a listed model must have, or null for none.</summary>
    public ModelCapabilityFilter? Require { get; init; }

    /// <summary>Whether <paramref name="model"/> matches this query.</summary>
    public bool Matches(ModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (ProviderKey is not null && !string.Equals(ProviderKey, model.Key.ProviderKey, StringComparison.OrdinalIgnoreCase))
            return false;
        if (BackendKey is not null && !string.Equals(BackendKey, model.Key.BackendKey, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(Search) &&
            !model.Key.ModelName.Contains(Search, StringComparison.OrdinalIgnoreCase) &&
            model.DisplayName?.Contains(Search, StringComparison.OrdinalIgnoreCase) != true)
            return false;
        return Require?.Matches(model.Capabilities) ?? true;
    }
}

/// <summary>
/// Capabilities a model must have. A requirement is met only by a known value: a model whose capability is unknown
/// (null) does not match a requirement for it.
/// </summary>
public sealed record ModelCapabilityFilter
{
    /// <summary>Gets whether the model must support tool calls.</summary>
    public bool? Tools { get; init; }

    /// <summary>Gets whether the model must reason.</summary>
    public bool? Reasoning { get; init; }

    /// <summary>Gets whether the model must accept attachments.</summary>
    public bool? Attachments { get; init; }

    /// <summary>Gets whether the model must support structured output.</summary>
    public bool? StructuredOutput { get; init; }

    /// <summary>Gets the input modalities the model must all accept.</summary>
    public IReadOnlyList<string>? InputModalities { get; init; }

    /// <summary>Gets the output modalities the model must all produce.</summary>
    public IReadOnlyList<string>? OutputModalities { get; init; }

    /// <summary>Whether <paramref name="capabilities"/> meets every requirement.</summary>
    public bool Matches(ModelCapabilities? capabilities)
    {
        if (!Meets(Tools, capabilities?.Tools) ||
            !Meets(Reasoning, capabilities?.Reasoning) ||
            !Meets(Attachments, capabilities?.Attachments) ||
            !Meets(StructuredOutput, capabilities?.StructuredOutput))
            return false;
        return Contains(InputModalities, capabilities?.InputModalities) &&
               Contains(OutputModalities, capabilities?.OutputModalities);

        static bool Meets(bool? required, bool? actual) => required is null || actual == required;

        static bool Contains(IReadOnlyList<string>? required, IReadOnlyList<string>? actual) =>
            required is null or { Count: 0 } ||
            (actual is not null && required.All(value => actual.Contains(value, StringComparer.OrdinalIgnoreCase)));
    }
}

/// <summary>What is known about one model. Every unknown field is null, and every known field has a source.</summary>
public sealed record ModelDescriptor
{
    /// <summary>Gets the model this descriptor describes.</summary>
    public required ModelKey Key { get; init; }

    /// <summary>Gets the human-readable name, or null when unknown.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Gets the token limits, or null when none is known.</summary>
    public ModelLimits? Limits { get; init; }

    /// <summary>Gets the capabilities, or null when none is known.</summary>
    public ModelCapabilities? Capabilities { get; init; }

    /// <summary>Gets the list prices, or null when unknown.</summary>
    public ModelPricing? Pricing { get; init; }

    /// <summary>Gets the release and lifecycle details, or null when unknown.</summary>
    public ModelLifecycle? Lifecycle { get; init; }

    /// <summary>
    /// Gets where each populated field came from, keyed by field path (<see cref="ModelFieldPaths"/>). Use
    /// <see cref="Attribute"/> to fill it for a descriptor that has a single source.
    /// </summary>
    public IReadOnlyDictionary<string, ModelFieldSource> Sources { get; init; } =
        new Dictionary<string, ModelFieldSource>(StringComparer.Ordinal);

    /// <summary>
    /// Gets the sources that could not answer or that contradicted the resolved value. A failing source is
    /// recorded here and skipped; it never fails the caller.
    /// </summary>
    public IReadOnlyList<ModelCatalogDiagnostic> Diagnostics { get; init; } = [];

    /// <summary>The field paths of this descriptor that hold a value.</summary>
    public IEnumerable<string> PopulatedFields()
    {
        if (DisplayName is not null) yield return ModelFieldPaths.DisplayName;
        if (Limits?.ContextWindow is not null) yield return ModelFieldPaths.ContextWindow;
        if (Limits?.InputTokens is not null) yield return ModelFieldPaths.InputTokens;
        if (Limits?.OutputTokens is not null) yield return ModelFieldPaths.OutputTokens;
        if (Capabilities is { } capabilities)
        {
            if (capabilities.Tools is not null) yield return ModelFieldPaths.Tools;
            if (capabilities.Reasoning is not null) yield return ModelFieldPaths.Reasoning;
            if (capabilities.ReasoningEfforts is not null) yield return ModelFieldPaths.ReasoningEfforts;
            if (capabilities.DefaultReasoningEffort is not null) yield return ModelFieldPaths.DefaultReasoningEffort;
            if (capabilities.Temperature is not null) yield return ModelFieldPaths.Temperature;
            if (capabilities.Attachments is not null) yield return ModelFieldPaths.Attachments;
            if (capabilities.StructuredOutput is not null) yield return ModelFieldPaths.StructuredOutput;
            if (capabilities.InputModalities is not null) yield return ModelFieldPaths.InputModalities;
            if (capabilities.OutputModalities is not null) yield return ModelFieldPaths.OutputModalities;
        }
        if (Pricing is not null) yield return ModelFieldPaths.Pricing;
        if (Lifecycle is { } lifecycle)
        {
            if (lifecycle.Family is not null) yield return ModelFieldPaths.Family;
            if (lifecycle.ReleaseDate is not null) yield return ModelFieldPaths.ReleaseDate;
            if (lifecycle.Status is not null) yield return ModelFieldPaths.Status;
            if (lifecycle.OpenWeights is not null) yield return ModelFieldPaths.OpenWeights;
            if (lifecycle.ShutdownDate is not null) yield return ModelFieldPaths.ShutdownDate;
        }
    }

    /// <summary>
    /// Returns a copy whose <see cref="Sources"/> names <paramref name="sourceId"/> for every populated field, for a
    /// descriptor that comes from one source.
    /// </summary>
    /// <param name="sourceId">The source, normally the provider key that produced the values.</param>
    /// <param name="confidence">How the source knows the values.</param>
    /// <param name="observedAt">When the source produced the values, or null when unknown.</param>
    public ModelDescriptor Attribute(
        string sourceId,
        ModelFieldConfidence confidence,
        DateTimeOffset? observedAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        var source = new ModelFieldSource(sourceId, confidence, observedAt);
        return this with
        {
            Sources = PopulatedFields().ToDictionary(path => path, _ => source, StringComparer.Ordinal)
        };
    }
}

/// <summary>Token limits. A null limit is unknown, not unlimited.</summary>
/// <param name="ContextWindow">The total tokens of input and output together.</param>
/// <param name="InputTokens">The most input tokens one request may carry.</param>
/// <param name="OutputTokens">The most tokens one response may produce.</param>
public sealed record ModelLimits(long? ContextWindow, long? InputTokens, long? OutputTokens)
{
    /// <summary>
    /// The most input tokens one request may carry: <see cref="InputTokens"/> when known, otherwise
    /// <see cref="ContextWindow"/>, otherwise null.
    /// </summary>
    public long? EffectiveInputTokens => InputTokens ?? ContextWindow;
}

/// <summary>Model capabilities. Every member is nullable: unknown is distinct from unsupported.</summary>
public sealed record ModelCapabilities
{
    /// <summary>Gets whether the model supports tool calls.</summary>
    public bool? Tools { get; init; }

    /// <summary>Gets whether the model reasons before answering.</summary>
    public bool? Reasoning { get; init; }

    /// <summary>Gets the reasoning efforts the model accepts.</summary>
    public IReadOnlyList<string>? ReasoningEfforts { get; init; }

    /// <summary>Gets the reasoning effort the model uses when none is requested.</summary>
    public string? DefaultReasoningEffort { get; init; }

    /// <summary>Gets whether the model accepts a sampling temperature.</summary>
    public bool? Temperature { get; init; }

    /// <summary>Gets whether the model accepts attachments.</summary>
    public bool? Attachments { get; init; }

    /// <summary>Gets whether the model supports structured output.</summary>
    public bool? StructuredOutput { get; init; }

    /// <summary>Gets the input modalities, such as <c>text</c> and <c>image</c>.</summary>
    public IReadOnlyList<string>? InputModalities { get; init; }

    /// <summary>Gets the output modalities.</summary>
    public IReadOnlyList<string>? OutputModalities { get; init; }
}

/// <summary>List prices per million tokens. A source's pricing is one value: it is never combined with another's.</summary>
public sealed record ModelPricing
{
    /// <summary>Gets the ISO 4217 currency of every price.</summary>
    public required string Currency { get; init; }

    /// <summary>Gets the price of a million input tokens.</summary>
    public decimal? InputPerMillion { get; init; }

    /// <summary>Gets the price of a million output tokens.</summary>
    public decimal? OutputPerMillion { get; init; }

    /// <summary>Gets the price of a million reasoning tokens, when it differs from output.</summary>
    public decimal? ReasoningPerMillion { get; init; }

    /// <summary>Gets the price of a million cached input tokens read.</summary>
    public decimal? CacheReadPerMillion { get; init; }

    /// <summary>Gets the price of a million input tokens written to the cache.</summary>
    public decimal? CacheWritePerMillion { get; init; }

    /// <summary>Gets the price of a million audio input tokens.</summary>
    public decimal? InputAudioPerMillion { get; init; }

    /// <summary>Gets the price of a million audio output tokens.</summary>
    public decimal? OutputAudioPerMillion { get; init; }

    /// <summary>Gets the prices that replace these when a request crosses a threshold.</summary>
    public IReadOnlyList<ModelPricingTier>? Tiers { get; init; }
}

/// <summary>Prices that apply instead of the base prices once a request crosses a threshold.</summary>
public sealed record ModelPricingTier
{
    /// <summary>Gets what the threshold measures, as the source names it, such as <c>context</c> (the request's input tokens).</summary>
    public required string Kind { get; init; }

    /// <summary>Gets the threshold in tokens.</summary>
    public required long Threshold { get; init; }

    /// <summary>Gets the price of a million input tokens.</summary>
    public decimal? InputPerMillion { get; init; }

    /// <summary>Gets the price of a million output tokens.</summary>
    public decimal? OutputPerMillion { get; init; }

    /// <summary>Gets the price of a million reasoning tokens.</summary>
    public decimal? ReasoningPerMillion { get; init; }

    /// <summary>Gets the price of a million cached input tokens read.</summary>
    public decimal? CacheReadPerMillion { get; init; }

    /// <summary>Gets the price of a million input tokens written to the cache.</summary>
    public decimal? CacheWritePerMillion { get; init; }

    /// <summary>Gets the price of a million audio input tokens.</summary>
    public decimal? InputAudioPerMillion { get; init; }

    /// <summary>Gets the price of a million audio output tokens.</summary>
    public decimal? OutputAudioPerMillion { get; init; }
}

/// <summary>Release and lifecycle details.</summary>
/// <param name="Family">The model family, such as <c>gpt</c>.</param>
/// <param name="ReleaseDate">The release date as the source states it.</param>
/// <param name="Status">The lifecycle status as the source states it, such as <c>deprecated</c>.</param>
/// <param name="OpenWeights">Whether the weights are published.</param>
/// <param name="ShutdownDate">The date the provider stops serving the model, as <c>yyyy-MM-dd</c>, or null when none is announced.</param>
public sealed record ModelLifecycle(
    string? Family,
    string? ReleaseDate,
    string? Status,
    bool? OpenWeights,
    string? ShutdownDate = null);

/// <summary>Where one descriptor field came from.</summary>
/// <param name="SourceId">The source, normally a provider key such as <c>modelsdev</c> or <c>ollama</c>.</param>
/// <param name="Confidence">How the source knows the value.</param>
/// <param name="ObservedAt">When the source produced the value, or null when unknown.</param>
public sealed record ModelFieldSource(string SourceId, ModelFieldConfidence Confidence, DateTimeOffset? ObservedAt);

/// <summary>How a source knows a descriptor value.</summary>
public enum ModelFieldConfidence
{
    /// <summary>The host declared it.</summary>
    Declared,
    /// <summary>The model's own provider reported it for this connection.</summary>
    Reported,
    /// <summary>It was learned from the model's behaviour in this runtime.</summary>
    Observed,
    /// <summary>A cross-provider catalog lists it.</summary>
    Cataloged
}

/// <summary>A source that could not answer, or whose value contradicted the one that was resolved.</summary>
/// <param name="SourceId">The source the diagnostic is about.</param>
/// <param name="Code">A stable code, such as <c>model_catalog.source_failed</c>.</param>
/// <param name="Message">A human-readable explanation.</param>
public sealed record ModelCatalogDiagnostic(string SourceId, string Code, string Message);

/// <summary>The field paths used as <see cref="ModelDescriptor.Sources"/> keys.</summary>
public static class ModelFieldPaths
{
    /// <summary><see cref="ModelDescriptor.DisplayName"/>.</summary>
    public const string DisplayName = "displayName";
    /// <summary><see cref="ModelLimits.ContextWindow"/>.</summary>
    public const string ContextWindow = "limits.contextWindow";
    /// <summary><see cref="ModelLimits.InputTokens"/>.</summary>
    public const string InputTokens = "limits.inputTokens";
    /// <summary><see cref="ModelLimits.OutputTokens"/>.</summary>
    public const string OutputTokens = "limits.outputTokens";
    /// <summary><see cref="ModelCapabilities.Tools"/>.</summary>
    public const string Tools = "capabilities.tools";
    /// <summary><see cref="ModelCapabilities.Reasoning"/>.</summary>
    public const string Reasoning = "capabilities.reasoning";
    /// <summary><see cref="ModelCapabilities.ReasoningEfforts"/>.</summary>
    public const string ReasoningEfforts = "capabilities.reasoningEfforts";
    /// <summary><see cref="ModelCapabilities.DefaultReasoningEffort"/>.</summary>
    public const string DefaultReasoningEffort = "capabilities.defaultReasoningEffort";
    /// <summary><see cref="ModelCapabilities.Temperature"/>.</summary>
    public const string Temperature = "capabilities.temperature";
    /// <summary><see cref="ModelCapabilities.Attachments"/>.</summary>
    public const string Attachments = "capabilities.attachments";
    /// <summary><see cref="ModelCapabilities.StructuredOutput"/>.</summary>
    public const string StructuredOutput = "capabilities.structuredOutput";
    /// <summary><see cref="ModelCapabilities.InputModalities"/>.</summary>
    public const string InputModalities = "capabilities.inputModalities";
    /// <summary><see cref="ModelCapabilities.OutputModalities"/>.</summary>
    public const string OutputModalities = "capabilities.outputModalities";
    /// <summary><see cref="ModelDescriptor.Pricing"/>, which is resolved as one value.</summary>
    public const string Pricing = "pricing";
    /// <summary><see cref="ModelLifecycle.Family"/>.</summary>
    public const string Family = "lifecycle.family";
    /// <summary><see cref="ModelLifecycle.ReleaseDate"/>.</summary>
    public const string ReleaseDate = "lifecycle.releaseDate";
    /// <summary><see cref="ModelLifecycle.Status"/>.</summary>
    public const string Status = "lifecycle.status";
    /// <summary><see cref="ModelLifecycle.OpenWeights"/>.</summary>
    public const string OpenWeights = "lifecycle.openWeights";
    /// <summary><see cref="ModelLifecycle.ShutdownDate"/>.</summary>
    public const string ShutdownDate = "lifecycle.shutdownDate";
}
