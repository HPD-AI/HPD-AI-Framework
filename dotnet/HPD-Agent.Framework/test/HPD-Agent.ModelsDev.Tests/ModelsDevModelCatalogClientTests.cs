using FluentAssertions;
using HPD.Agent.Providers;

namespace HPD.Agent.ModelsDev.Tests;

public sealed class ModelsDevModelCatalogClientTests
{
    private static readonly DateTimeOffset RetrievedAt = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Describes_a_mapped_model_with_every_value_labelled_cataloged()
    {
        var client = new ModelsDevModelCatalogClient(Store());

        var model = await client.GetModelAsync(new ModelKey("openai", "codex", "gpt-a"));

        model.Should().NotBeNull();
        model!.Key.Should().Be(new ModelKey("openai", "codex", "gpt-a"));
        model.DisplayName.Should().Be("GPT A");
        model.Limits.Should().Be(new ModelLimits(128_000, null, 16_000));
        model.Capabilities!.Tools.Should().BeTrue();
        model.Capabilities.Reasoning.Should().BeTrue();
        model.Capabilities.InputModalities.Should().Equal("text", "image");
        model.Pricing!.Currency.Should().Be("USD");
        model.Pricing.InputPerMillion.Should().Be(2.5m);
        model.Pricing.OutputPerMillion.Should().Be(10m);
        model.Pricing.Tiers.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Kind = "context",
            Threshold = 200_000L,
            InputPerMillion = 5m,
            OutputPerMillion = 20m
        });
        model.Lifecycle.Should().Be(new ModelLifecycle("gpt", "2026-01-01", "beta", false));
        model.Sources.Keys.Should().Contain([
            ModelFieldPaths.ContextWindow, ModelFieldPaths.OutputTokens, ModelFieldPaths.Pricing, ModelFieldPaths.Tools
        ]);
        model.Sources.Should().NotContainKey(ModelFieldPaths.InputTokens);
        model.Sources.Values.Should().AllBeEquivalentTo(
            new ModelFieldSource("modelsdev", ModelFieldConfidence.Cataloged, RetrievedAt));
    }

    [Fact]
    public async Task Answers_null_for_unknown_models_and_unmapped_providers()
    {
        var client = new ModelsDevModelCatalogClient(Store());

        (await client.GetModelAsync(new ModelKey("openai", "default", "missing"))).Should().BeNull();
        (await client.GetModelAsync(new ModelKey("unmapped", "default", "gpt-a"))).Should().BeNull();
    }

    [Fact]
    public async Task Leaves_unstated_values_null()
    {
        var model = await new ModelsDevModelCatalogClient(Store())
            .GetModelAsync(new ModelKey("google-ai", "default", "gemini"));

        model!.Limits.Should().BeNull();
        model.Pricing.Should().BeNull();
        model.Sources.Should().NotContainKey(ModelFieldPaths.ContextWindow);
    }

    [Fact]
    public async Task Lists_models_by_hpd_provider_key_and_filters()
    {
        var client = new ModelsDevModelCatalogClient(Store());

        var all = await client.ListModelsAsync(new ModelQuery()).ToListAsync();
        var tools = await client.ListModelsAsync(new ModelQuery
        {
            ProviderKey = "openai",
            BackendKey = "default",
            Require = new ModelCapabilityFilter { Tools = true }
        }).ToListAsync();
        var search = await client.ListModelsAsync(new ModelQuery { Search = "gpt b" }).ToListAsync();

        all.Select(static model => model.Key.ToString()).Should().Equal("google-ai//gemini", "openai//gpt-a", "openai//gpt-b");
        tools.Should().ContainSingle().Which.Key.Should().Be(new ModelKey("openai", "default", "gpt-a"));
        search.Should().ContainSingle().Which.Key.ModelName.Should().Be("gpt-b");
    }

    [Fact]
    public void The_provider_declares_only_the_model_catalog_family_without_a_bound_model()
    {
        var metadata = new ModelsDevCatalogProvider().GetMetadata();

        metadata.ProviderKey.Should().Be("modelsdev");
        metadata.Families.Should().ContainSingle().Which.Value.BindsModelToClient.Should().BeFalse();
        metadata.Families.Keys.Should().Equal(ProviderClientFamily.ModelCatalog);
    }

    private static ModelsDevStore Store()
    {
        var database = new ModelsDevDatabase
        {
            Providers = new(StringComparer.OrdinalIgnoreCase)
            {
                ["openai"] = new ModelsDevProvider
                {
                    Models = new(StringComparer.OrdinalIgnoreCase)
                    {
                        ["gpt-b"] = new ModelsDevModel { Name = "GPT B" },
                        ["gpt-a"] = new ModelsDevModel
                        {
                            Name = "GPT A",
                            Family = "gpt",
                            Limit = new ModelsDevLimit { Context = 128_000, Output = 16_000 },
                            Modalities = new ModelsDevModalities { Input = ["text", "image"], Output = ["text"] },
                            Reasoning = true,
                            ToolCall = true,
                            ReleaseDate = "2026-01-01",
                            Status = "beta",
                            Cost = new ModelsDevCost
                            {
                                Input = 2.5m,
                                Output = 10m,
                                Tiers =
                                [
                                    new ModelsDevCostTier
                                    {
                                        Tier = new ModelsDevCostTierSelector { Type = "context", Size = 200_000 },
                                        Input = 5m,
                                        Output = 20m
                                    }
                                ]
                            }
                        }
                    }
                },
                ["google"] = new ModelsDevProvider
                {
                    Models = new(StringComparer.OrdinalIgnoreCase) { ["gemini"] = new ModelsDevModel() }
                }
            }
        };
        return ModelsDevStore.FromSnapshot(new ModelsDevCatalogSnapshot(database, RetrievedAt, null,
            new string('a', 64), new Uri("https://models.dev/api.json"), ModelsDevCatalogOrigin.Supplied));
    }
}
