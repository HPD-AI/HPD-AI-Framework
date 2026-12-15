using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>Where a catalog-priced valuation got its prices.</summary>
/// <param name="Model">The model whose descriptor supplied the prices.</param>
/// <param name="CatalogSourceId">The catalog source of the pricing field, or null when the descriptor names none.</param>
/// <param name="CatalogObservedAt">When that source produced the pricing, or null when unknown.</param>
/// <param name="AlgorithmRevision">The revision of the valuation algorithm.</param>
public sealed record CatalogPricingValuationProvenance(
    CatalogPricingModelReference Model,
    string? CatalogSourceId,
    DateTimeOffset? CatalogObservedAt,
    string AlgorithmRevision) : ProviderUsageValuationProvenance
{
    /// <inheritdoc />
    public override ProviderUsageValuationAuthorityKind? AuthorityKind => ProviderUsageValuationAuthorityKind.CatalogEstimate;
}

/// <summary>The model a catalog was asked about.</summary>
public sealed record CatalogPricingModelReference(string ProviderKey, string BackendKey, string ModelName);

/// <summary>A usage count normalized into exclusive, separately priced buckets.</summary>
public sealed record CatalogPricingNormalizedUsage(
    long? StandardInput,
    long? CachedInput,
    long? CacheWriteInput,
    long? AudioInput,
    long? StandardOutput,
    long? ReasoningOutput,
    long? AudioOutput,
    long? ContextInput,
    IReadOnlyDictionary<string, long> UnmappedCounts,
    IReadOnlyList<ProviderUsageValuationDiagnostic> Diagnostics);

/// <summary>The inputs of one catalog-priced valuation.</summary>
public sealed record CatalogPricingValuationDetails(
    CatalogPricingNormalizedUsage NormalizedUsage,
    CatalogPricingModelReference Model) : ProviderUsageValuationDetails;

/// <summary>Which price set priced one component.</summary>
public sealed record CatalogPricingRateSelection(
    string RateSet,
    long? ContextThreshold,
    bool UsedFallback,
    string? FallbackReason) : ProviderValuationComponentProvenance;

/// <summary>
/// Values usage from <see cref="ModelDescriptor.Pricing"/> of the model the usage names, as one
/// <see cref="IModelCatalogClient"/> describes it.
/// </summary>
public sealed class CatalogPricingValuationAuthority : IProviderUsageValuationAuthority
{
    /// <summary>The current revision of the valuation algorithm.</summary>
    public const string CurrentAlgorithmRevision = "catalog-pricing-v1";

    /// <summary>The backend key used to look a model up when none is given.</summary>
    public const string DefaultBackendKey = "default";

    private const decimal TokenRateDenominator = 1_000_000m;
    private const string ContextTierKind = "context";
    private readonly IModelCatalogClient _catalog;
    private readonly string _backendKey;
    private readonly bool _allowReasoningOutputRateFallback;

    /// <summary>Creates the authority.</summary>
    /// <param name="catalog">The catalog that describes models and their prices.</param>
    /// <param name="backendKey">The backend key the catalog is asked about; usage records do not carry one.</param>
    /// <param name="allowReasoningOutputRateFallback">Prices reasoning tokens at the output rate when no reasoning rate exists.</param>
    public CatalogPricingValuationAuthority(
        IModelCatalogClient catalog,
        string backendKey = DefaultBackendKey,
        bool allowReasoningOutputRateFallback = false)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _backendKey = backendKey ?? throw new ArgumentNullException(nameof(backendKey));
        _allowReasoningOutputRateFallback = allowReasoningOutputRateFallback;
    }

    /// <inheritdoc />
    public string AuthorityId => "catalog-pricing";

    /// <inheritdoc />
    public async ValueTask<ProviderUsageValuation> ValueAsync(
        ProviderUsageValuationInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var measurement = input.Measurement;
        if (measurement.Usage is null)
            return Unavailable(measurement, "usage_missing", "The provider operation reported no usage.");
        if (string.IsNullOrWhiteSpace(measurement.ProviderKey))
            return Unavailable(measurement, "provider_missing", "The provider identity is missing.");
        if (string.IsNullOrWhiteSpace(measurement.ModelId))
            return Unavailable(measurement, "model_missing", "The model identity is missing.");

        var key = new ModelKey(measurement.ProviderKey, _backendKey, measurement.ModelId);
        var descriptor = await _catalog.GetModelAsync(key, cancellationToken).ConfigureAwait(false);
        if (descriptor is null)
            return Unavailable(measurement, "model_unresolved", "The catalog does not know the observed model.");
        if (descriptor.Pricing is not { } pricing)
            return Unavailable(measurement, "pricing_missing", "The catalog describes the model without pricing.");
        if (string.IsNullOrWhiteSpace(pricing.Currency))
            return Unavailable(measurement, "currency_missing", "The catalog pricing names no currency.");

        var model = new CatalogPricingModelReference(key.ProviderKey, key.BackendKey, key.ModelName);
        var normalized = Normalize(measurement.Usage);
        if (normalized.Diagnostics.Any(static diagnostic => diagnostic.Severity == ProviderUsageValuationDiagnosticSeverity.Error))
            return Invalid(measurement, normalized.Diagnostics);

        var rates = SelectRates(pricing, normalized.ContextInput);
        var components = new List<ProviderUsageValuationComponent>();
        var unpriced = new List<ProviderUsageUnpricedQuantity>();
        var diagnostics = normalized.Diagnostics.ToList();
        var missingInputUncertainty = !measurement.Usage.InputTokenCount.HasValue;
        if (missingInputUncertainty)
        {
            diagnostics.Add(new("input_count_missing",
                "Input usage was not reported; independently priceable output is only a partial estimate.",
                ProviderUsageValuationDiagnosticSeverity.Warning));
        }

        var currency = pricing.Currency;
        Price("input", normalized.StandardInput, rates?.Input, rates, currency, components, unpriced);
        Price("cache_read", normalized.CachedInput, rates?.CacheRead, rates, currency, components, unpriced);
        Price("cache_write", normalized.CacheWriteInput, rates?.CacheWrite, rates, currency, components, unpriced);
        Price("input_audio", normalized.AudioInput, rates?.InputAudio, rates, currency, components, unpriced);
        Price("output", normalized.StandardOutput, rates?.Output, rates, currency, components, unpriced);
        var reasoningRate = rates?.Reasoning;
        var reasoningFallback = false;
        if (normalized.ReasoningOutput.HasValue && reasoningRate is null && _allowReasoningOutputRateFallback)
        {
            reasoningRate = rates?.Output;
            reasoningFallback = reasoningRate.HasValue;
        }
        Price("reasoning", normalized.ReasoningOutput, reasoningRate, rates, currency, components, unpriced,
            reasoningFallback, reasoningFallback ? "reasoning-rate-missing" : null);
        Price("output_audio", normalized.AudioOutput, rates?.OutputAudio, rates, currency, components, unpriced);
        foreach (var count in normalized.UnmappedCounts)
            unpriced.Add(new(count.Key, count.Value, "count", "No catalog pricing dimension."));

        if (components.Count == 0)
            return Unavailable(measurement, "no_priceable_usage", "No reported quantity has a determinable catalog rate.");
        var amount = components.Sum(static component => component.Amount);
        var status = missingInputUncertainty || unpriced.Count > 0
            ? ProviderUsageValuationStatus.Partial
            : ProviderUsageValuationStatus.Complete;
        descriptor.Sources.TryGetValue(ModelFieldPaths.Pricing, out var source);
        return new(measurement.SourceEventId, AuthorityId, ProviderUsageValuationAuthorityKind.CatalogEstimate,
            status, amount, currency, components, unpriced,
            new CatalogPricingValuationProvenance(model, source?.SourceId, source?.ObservedAt, CurrentAlgorithmRevision),
            new CatalogPricingValuationDetails(normalized, model), diagnostics);
    }

    private static CatalogPricingNormalizedUsage Normalize(UsageDetails usage)
    {
        var counts = usage.AdditionalCounts is null
            ? new Dictionary<string, long>(StringComparer.Ordinal)
            : new Dictionary<string, long>(usage.AdditionalCounts, StringComparer.Ordinal);
        long? Consume(string key) => counts.Remove(key, out var value) ? value : null;
        var diagnostics = new List<ProviderUsageValuationDiagnostic>();
        void Error(string code, string message)
            => diagnostics.Add(new(code, message, ProviderUsageValuationDiagnosticSeverity.Error));

        var cacheWrite = Consume(AgentUsageCountKeys.CacheWriteInputTokens);
        var cacheWrite5Minute = Consume(AgentUsageCountKeys.CacheWriteInputTokens5Minute);
        var cacheWrite1Hour = Consume(AgentUsageCountKeys.CacheWriteInputTokens1Hour);
        var cacheWriteParts = cacheWrite5Minute.GetValueOrDefault() + cacheWrite1Hour.GetValueOrDefault();
        if (cacheWrite.HasValue && (cacheWrite5Minute.HasValue || cacheWrite1Hour.HasValue) && cacheWrite.Value != cacheWriteParts)
            Error("cache_write_counts_conflict", "Aggregate and duration-specific cache-write counts disagree.");
        cacheWrite ??= cacheWrite5Minute.HasValue || cacheWrite1Hour.HasValue ? cacheWriteParts : null;
        var input = usage.InputTokenCount;
        var cached = usage.CachedInputTokenCount;
#pragma warning disable MEAI001
        var audioInput = usage.InputAudioTokenCount;
        var output = usage.OutputTokenCount;
        var reasoning = usage.ReasoningTokenCount;
        var audioOutput = usage.OutputAudioTokenCount;
#pragma warning restore MEAI001

        static long? Subtract(long? total, params long?[] portions)
            => total.HasValue ? total.Value - portions.Where(static value => value.HasValue).Sum(static value => value!.Value) : null;
        var standardInput = Subtract(input, cached, cacheWrite, audioInput);
        var standardOutput = Subtract(output, reasoning, audioOutput);
        if (new[] { standardInput, standardOutput, cached, cacheWrite, audioInput, reasoning, audioOutput }
            .Any(static value => value < 0))
            Error("negative_exclusive_bucket", "A reported subdivision exceeds its inclusive parent total.");
        if (cached > 0 && audioInput > 0)
            Error("cached_audio_overlap_unknown", "Cached and audio input overlap is not reported by the provider.");
        if (cacheWrite > 0 && audioInput > 0)
            Error("cache_write_audio_overlap_unknown", "Cache-write and audio input overlap is not reported by the provider.");
        if (reasoning > 0 && audioOutput > 0)
            Error("reasoning_audio_overlap_unknown", "Reasoning and audio output overlap is not reported by the provider.");
        return new(standardInput, cached, cacheWrite, audioInput, standardOutput, reasoning, audioOutput,
            input, counts, diagnostics);
    }

    private static RateSet? SelectRates(ModelPricing pricing, long? contextInput)
    {
        var tiers = pricing.Tiers?.Where(static tier => string.Equals(tier.Kind, ContextTierKind, StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];
        if (tiers.Length > 0 && !contextInput.HasValue) return null;
        var tier = tiers.Where(item => contextInput > item.Threshold)
            .OrderByDescending(static item => item.Threshold).FirstOrDefault();
        return tier is null
            ? new("base", null, pricing.InputPerMillion, pricing.OutputPerMillion, pricing.ReasoningPerMillion,
                pricing.CacheReadPerMillion, pricing.CacheWritePerMillion, pricing.InputAudioPerMillion, pricing.OutputAudioPerMillion)
            : new("tier", tier.Threshold, tier.InputPerMillion, tier.OutputPerMillion, tier.ReasoningPerMillion,
                tier.CacheReadPerMillion, tier.CacheWritePerMillion, tier.InputAudioPerMillion, tier.OutputAudioPerMillion);
    }

    private static void Price(string category, long? quantity, decimal? rate, RateSet? rateSet, string currency,
        List<ProviderUsageValuationComponent> components, List<ProviderUsageUnpricedQuantity> unpriced,
        bool fallback = false, string? fallbackReason = null)
    {
        if (!quantity.HasValue) return;
        if (!rate.HasValue || rateSet is null)
        {
            unpriced.Add(new(category, quantity.Value, "token", rateSet is null ? "Context tier cannot be selected." : "Catalog rate is missing."));
            return;
        }
        var amount = quantity.Value * rate.Value / TokenRateDenominator;
        components.Add(new(category, quantity.Value, "token", rate, currency, TokenRateDenominator, "token", amount,
            new CatalogPricingRateSelection(rateSet.Name, rateSet.ContextThreshold, fallback, fallbackReason)));
    }

    private ProviderUsageValuation Unavailable(ProviderUsageMeasurement measurement, string code, string message)
        => ProviderUsageValuation.Unavailable(measurement.SourceEventId, AuthorityId,
            ProviderUsageValuationAuthorityKind.CatalogEstimate, CurrentAlgorithmRevision, code, message);

    private ProviderUsageValuation Invalid(ProviderUsageMeasurement measurement, IReadOnlyList<ProviderUsageValuationDiagnostic> source)
        => new(measurement.SourceEventId, AuthorityId, ProviderUsageValuationAuthorityKind.CatalogEstimate,
            ProviderUsageValuationStatus.InvalidUsage, null, null, [], [],
            new AuthorityAttemptValuationProvenance(AuthorityId, CurrentAlgorithmRevision, "invalid_usage"), null,
            source.Select(static diagnostic => diagnostic with { Severity = ProviderUsageValuationDiagnosticSeverity.Error }).ToArray());

    private sealed record RateSet(string Name, long? ContextThreshold, decimal? Input, decimal? Output,
        decimal? Reasoning, decimal? CacheRead, decimal? CacheWrite, decimal? InputAudio, decimal? OutputAudio);
}
