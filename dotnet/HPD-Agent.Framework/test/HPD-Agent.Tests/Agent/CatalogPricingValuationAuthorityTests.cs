using HPD.Agent.Serialization;
using System.Text.Json;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests;

public sealed class CatalogPricingValuationAuthorityTests
{
    [Fact]
    public async Task Values_exclusive_standard_cached_and_reasoning_buckets()
    {
        var authority = Create(new ModelPricing
        {
            Currency = "USD", InputPerMillion = 2m, OutputPerMillion = 10m, CacheReadPerMillion = 1m, ReasoningPerMillion = 12m
        });
        var result = await authority.ValueAsync(new(Input(new UsageDetails
        {
            InputTokenCount = 1_000_000, CachedInputTokenCount = 200_000,
            OutputTokenCount = 500_000, ReasoningTokenCount = 100_000
        }), []));

        Assert.Equal(ProviderUsageValuationStatus.Complete, result.Status);
        Assert.Equal(7m, result.Amount);
        Assert.Equal("USD", result.Currency);
        Assert.Contains(result.Components, item => item.Category == "input" && item.Quantity == 800_000);
        Assert.Equal(result.Amount, result.Components.Sum(item => item.Amount));
    }

    [Fact]
    public async Task Tier_uses_greatest_threshold_strictly_below_original_input()
    {
        var authority = Create(TieredPricing());
        var result = await authority.ValueAsync(new(Input(new UsageDetails { InputTokenCount = 200, OutputTokenCount = 10 }), []));

        var input = result.Components.Single(item => item.Category == "input");
        Assert.Equal(3m, input.RateAmount);
        var selection = Assert.IsType<CatalogPricingRateSelection>(input.RateSelection);
        Assert.Equal("tier", selection.RateSet);
        Assert.Equal(100, selection.ContextThreshold);
    }

    [Fact]
    public async Task Tier_selects_higher_threshold_and_base_rates_at_or_below_lowest()
    {
        var authority = Create(TieredPricing());

        var high = await authority.ValueAsync(new(Input(new UsageDetails { InputTokenCount = 201 }), []));
        Assert.Equal(5m, high.Components.Single().RateAmount);

        var edge = await authority.ValueAsync(new(Input(new UsageDetails { InputTokenCount = 100 }), []));
        Assert.Equal(1m, edge.Components.Single().RateAmount);
        Assert.Equal("base", Assert.IsType<CatalogPricingRateSelection>(edge.Components.Single().RateSelection).RateSet);
    }

    [Fact]
    public async Task Output_only_tiered_usage_remains_unavailable_without_context_input()
    {
        var result = await Create(TieredPricing()).ValueAsync(new(Input(new UsageDetails { OutputTokenCount = 10 }), []));

        Assert.Equal(ProviderUsageValuationStatus.Unavailable, result.Status);
        Assert.Null(result.Amount);
    }

    [Fact]
    public async Task Output_only_untiered_usage_is_partial()
    {
        var result = await Create(new ModelPricing { Currency = "USD", InputPerMillion = 1m, OutputPerMillion = 2m })
            .ValueAsync(new(Input(new UsageDetails { OutputTokenCount = 10 }), []));

        Assert.Equal(ProviderUsageValuationStatus.Partial, result.Status);
        Assert.Equal(0.00002m, result.Amount);
        Assert.Contains(result.Diagnostics, item => item.Code == "input_count_missing");
    }

    [Fact]
    public async Task Contradictory_subdivisions_are_invalid_not_clamped()
    {
        var result = await Create(new ModelPricing { Currency = "USD", InputPerMillion = 1m, CacheReadPerMillion = 1m })
            .ValueAsync(new(Input(new UsageDetails { InputTokenCount = 10, CachedInputTokenCount = 11 }), []));

        Assert.Equal(ProviderUsageValuationStatus.InvalidUsage, result.Status);
        Assert.Null(result.Amount);
    }

    [Fact]
    public async Task Currency_comes_from_catalog_pricing()
    {
        var result = await Create(new ModelPricing { Currency = "EUR", InputPerMillion = 1m })
            .ValueAsync(new(Input(new UsageDetails { InputTokenCount = 1_000_000 }), []));

        Assert.Equal("EUR", result.Currency);
        Assert.All(result.Components, item => Assert.Equal("EUR", item.RateCurrency));
    }

    [Fact]
    public async Task Missing_pricing_or_descriptor_is_unavailable()
    {
        var noPricing = await Create(null).ValueAsync(new(Input(new UsageDetails { InputTokenCount = 10 }), []));
        Assert.Equal(ProviderUsageValuationStatus.Unavailable, noPricing.Status);
        Assert.Contains(noPricing.Diagnostics, item => item.Code == "pricing_missing");

        var unknown = await new CatalogPricingValuationAuthority(new FakeCatalog(null))
            .ValueAsync(new(Input(new UsageDetails { InputTokenCount = 10 }), []));
        Assert.Equal(ProviderUsageValuationStatus.Unavailable, unknown.Status);
        Assert.Contains(unknown.Diagnostics, item => item.Code == "model_unresolved");
    }

    [Fact]
    public async Task Lookup_uses_provider_backend_and_model_of_the_usage()
    {
        var catalog = new FakeCatalog(new ModelDescriptor { Key = new("openai", "default", "gpt-test"),
            Pricing = new() { Currency = "USD", InputPerMillion = 1m } });
        await new CatalogPricingValuationAuthority(catalog)
            .ValueAsync(new(Input(new UsageDetails { InputTokenCount = 10 }), []));

        Assert.Equal(new ModelKey("openai", "default", "gpt-test"), catalog.LastKey);
    }

    [Fact]
    public async Task Valuation_round_trips_with_explicit_catalog_pricing_discriminators()
    {
        var result = await Create(new ModelPricing { Currency = "USD", InputPerMillion = 1m, OutputPerMillion = 2m })
            .ValueAsync(new(Input(new UsageDetails { InputTokenCount = 10 }), []));

        var json = JsonSerializer.Serialize(result, AgentEventJsonContext.Default.ProviderUsageValuation);
        var restored = JsonSerializer.Deserialize(json, AgentEventJsonContext.Default.ProviderUsageValuation);

        Assert.Contains("\"$type\"", json);
        Assert.Contains("\"catalog_pricing\"", json);
        Assert.Equal(result.Amount, restored!.Amount);
        var provenance = Assert.IsType<CatalogPricingValuationProvenance>(restored.Provenance);
        Assert.Equal(CatalogPricingValuationAuthority.CurrentAlgorithmRevision, provenance.AlgorithmRevision);
        Assert.IsType<CatalogPricingValuationDetails>(restored.Details);
        Assert.IsType<CatalogPricingRateSelection>(restored.Components.Single().RateSelection);
    }

    private static ModelPricing TieredPricing() => new()
    {
        Currency = "USD", InputPerMillion = 1m, OutputPerMillion = 2m,
        Tiers =
        [
            new() { Kind = "context", Threshold = 100, InputPerMillion = 3m, OutputPerMillion = 4m },
            new() { Kind = "context", Threshold = 200, InputPerMillion = 5m, OutputPerMillion = 6m }
        ]
    };

    private static CatalogPricingValuationAuthority Create(ModelPricing? pricing) => new(new FakeCatalog(
        new ModelDescriptor { Key = new("openai", "default", "gpt-test"), Pricing = pricing }));

    private static ProviderUsageMeasurement Input(UsageDetails usage) => new(
        "event-1", "turn-1", 1, "operation-1", null, 1,
        ProviderOperationKind.ChatModelResponse, ProviderClientFamily.Chat,
        ProviderOperationOutcome.Succeeded, usage, "openai", "gpt-test", "response-1");

    private sealed class FakeCatalog(ModelDescriptor? descriptor) : IModelCatalogClient
    {
        public ModelKey? LastKey { get; private set; }

        public ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
        {
            LastKey = model;
            return ValueTask.FromResult(descriptor);
        }

        public async IAsyncEnumerable<ModelDescriptor> ListModelsAsync(
            ModelQuery query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            if (descriptor is not null) yield return descriptor;
        }
    }
}
