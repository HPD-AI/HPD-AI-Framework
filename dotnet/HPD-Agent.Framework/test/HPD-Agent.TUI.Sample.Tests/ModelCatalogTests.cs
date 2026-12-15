using System.Runtime.CompilerServices;
using HPD.Agent.ModelsDev;
using HPD.Agent.Providers;
using HPD.Agent.TUI.Sample.Providers;

namespace HPD.Agent.TUI.Sample.Tests;

/// <summary>The sample's /model listing, over a fake <see cref="IModelCatalogClient"/>.</summary>
public sealed class ModelCatalogTests
{
    [Fact]
    public async Task Providers_AreTheCatalogsRegisteredUsableOnes_ReadyFirst()
    {
        var catalog = Catalog(
            Model("openrouter", "a"), Model("openrouter", "b"), Model("openai", "c"), Model("unusable", "d"), Model("anthropic", "e"));
        var state = new StaticModelsDevProviderState(new Dictionary<string, ModelsDevProviderStatus>
        {
            ["openai"] = new(true, true, false),
            ["openrouter"] = new(true, false, false)
        });
        var source = new ModelCatalog(catalog, state, () => ["openai", "openrouter", "anthropic"]);

        var providers = await source.GetProvidersAsync();

        Assert.Equal(["openai", "openrouter"], providers.Select(static provider => provider.Key));
        Assert.Equal([true, false], providers.Select(static provider => provider.IsReady));
        Assert.Equal("OpenAI", providers[0].Name);
    }

    [Fact]
    public async Task Models_AreTheProvidersOwn_StableFirst_ThenFree_ThenByName()
    {
        var catalog = Catalog(
            Model("openrouter", "zeta"),
            Model("openrouter", "beta", status: "beta"),
            Model("openrouter", "free-one", free: true),
            Model("openrouter", "alpha"),
            Model("openai", "elsewhere"));
        var source = new ModelCatalog(catalog, new StaticModelsDevProviderState(new Dictionary<string, ModelsDevProviderStatus>()), () => ["openrouter"]);

        var models = await source.GetModelsAsync("openrouter");

        Assert.Equal(["free-one", "alpha", "zeta", "beta"], models.Select(static model => model.Key.ModelName));
    }

    [Fact]
    public void Describe_WordsTheDescriptorsFields()
    {
        var model = Model("openrouter", "m", free: true, tools: false, context: 128_000);

        Assert.Equal("m  (free, no tools, 128k context)", ModelPresentation.Describe(model));
        Assert.Equal("bare", ModelPresentation.Describe(new ModelDescriptor { Key = new ModelKey("p", "", "bare") }));
    }

    private static FakeCatalog Catalog(params ModelDescriptor[] models) => new(models);

    private static ModelDescriptor Model(string provider, string name, string? status = null, bool free = false, bool tools = true, long? context = null)
        => new()
        {
            Key = new ModelKey(provider, "", name),
            Limits = context is null ? null : new ModelLimits(context, null, null),
            Capabilities = new ModelCapabilities { Tools = tools },
            Pricing = free ? new ModelPricing { Currency = "USD", InputPerMillion = 0m, OutputPerMillion = 0m } : null,
            Lifecycle = status is null ? null : new ModelLifecycle(null, null, status, null)
        };

    private sealed class FakeCatalog(IReadOnlyList<ModelDescriptor> models) : IModelCatalogClient
    {
        public ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(models.FirstOrDefault(candidate => candidate.Key == model));

        public async IAsyncEnumerable<ModelDescriptor> ListModelsAsync(
            ModelQuery query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var model in models.Where(query.Matches))
                yield return model;
            await Task.CompletedTask;
        }
    }
}
