using FluentAssertions;
using HPD.Agent.Providers;

namespace HPD.Agent.ModelsDev.Tests;

public sealed class ModelsDevProviderModelCatalogTests
{
    [Fact]
    public async Task Describes_the_models_of_each_mapped_provider_and_leaves_out_the_rest()
    {
        var catalog = new ModelsDevProviderModelCatalog(Store());

        var models = await catalog.GetModelsAsync(["openai", "google-ai", "unmapped"]);

        models.Keys.Should().BeEquivalentTo("openai", "google-ai");
        models["openai"].Select(static model => model.Id).Should().Equal("gpt-a", "gpt-b");
        var described = models["openai"][0];
        described.DisplayName.Should().Be("GPT A");
        described.ModelFamily.Should().Be("gpt");
        described.ContextWindow.Should().Be(128_000);
        described.MaxOutputTokens.Should().Be(16_000);
        described.InputModalities.Should().Equal("text", "image");
        described.OutputModalities.Should().Equal("text");
        described.SupportsReasoning.Should().BeTrue();
        described.SupportsToolCalls.Should().BeTrue();
        described.Status.Should().Be("beta");
        models["google-ai"].Should().ContainSingle().Which.Id.Should().Be("gemini");
    }

    [Fact]
    public async Task Reads_nothing_for_no_providers()
    {
        var catalog = new ModelsDevProviderModelCatalog(new ThrowingCatalog());

        (await catalog.GetModelsAsync([])).Should().BeEmpty();
    }

    [Fact]
    public void WithModelsDev_sets_the_runtime_model_catalog()
    {
        var builder = new AgentRuntimeBuilder();

        builder.WithModelsDev(Store()).Should().BeSameAs(builder);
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
                            Status = "beta"
                        }
                    }
                },
                ["google"] = new ModelsDevProvider
                {
                    Models = new(StringComparer.OrdinalIgnoreCase) { ["gemini"] = new ModelsDevModel() }
                }
            }
        };
        return ModelsDevStore.FromSnapshot(new ModelsDevCatalogSnapshot(database, DateTimeOffset.UnixEpoch, null,
            new string('a', 64), new Uri("https://models.dev/api.json"), ModelsDevCatalogOrigin.Supplied));
    }

    private sealed class ThrowingCatalog : IModelsDevCatalog
    {
        public ValueTask<ModelsDevCatalogSnapshot> GetSnapshotAsync(
            ModelsDevRefreshMode refreshMode = ModelsDevRefreshMode.IfStale,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The catalog must not be read.");
    }
}
