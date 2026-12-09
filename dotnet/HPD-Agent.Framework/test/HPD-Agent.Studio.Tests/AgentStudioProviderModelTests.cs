using System.Security.Claims;
using System.Text;
using System.Text.Json;
using HPD.AI.Platform.Studio;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.ModelsDev;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Agent.Studio.Tests;

/// <summary>The Providers page lists a composed provider's models from models.dev.</summary>
public sealed partial class AgentStudioLifecycleCommandTests
{
    [Fact]
    public async Task Provider_models_come_from_models_dev_for_composed_providers_only()
    {
        var database = new ModelsDevDatabase
        {
            Providers =
            {
                ["openai"] = new ModelsDevProvider
                {
                    Models =
                    {
                        ["gpt-b"] = new ModelsDevModel { Name = "GPT B", ToolCall = true, Reasoning = true,
                            Limit = new ModelsDevLimit { Context = 400_000, Output = 128_000 },
                            Cost = new ModelsDevCost { Input = 1.25m, Output = 10m, CacheRead = 0.125m },
                            Modalities = new ModelsDevModalities { Input = ["text", "image"], Output = ["text"] } },
                        ["gpt-a"] = new ModelsDevModel { Name = "GPT A" },
                    }
                }
            }
        };
        IModelsDevCatalog catalog = ModelsDevStore.FromSnapshot(new ModelsDevCatalogSnapshot(database, DateTimeOffset.UtcNow,
            null, "digest", new Uri("https://models.dev/api.json"), ModelsDevCatalogOrigin.Supplied));
        AgentRuntime runtime = await new AgentRuntimeBuilder()
            .AddAgent("assistant", new AgentConfig { Name = "assistant" })
            .BuildAsync();
        var host = new HPDAgentHost(runtime);
        var services = new ServiceCollection();
        services.AddSingleton(host);
        services.AddSingleton(catalog);
        services.AddSingleton<IAgentCompositionService>(new KeyedComposition(new AgentCompositionService(host)));
        await using ServiceProvider provider = services.BuildServiceProvider();
        var authority = new DefaultAgentStudioInspectionAuthority(provider);

        StudioFrameworkSurfaceResponse response = Assert.IsType<StudioFrameworkSurfaceResponse>(await authority.ObserveAsync(
            "provider.models.list", "providers/openai/models", "", ApplicationId,
            new ClaimsPrincipal(new ClaimsIdentity()), CancellationToken.None));
        using JsonDocument document = JsonDocument.Parse(Encoding.UTF8.GetString(response.GetBody()));
        JsonElement root = document.RootElement;
        Assert.Equal("current", root.GetProperty("state").GetString());
        Assert.Equal("Supplied", root.GetProperty("origin").GetString());
        JsonElement[] models = root.GetProperty("models").EnumerateArray().ToArray();
        Assert.Equal(["gpt-a", "gpt-b"], models.Select(static value => value.GetProperty("id").GetString()));
        JsonElement b = models[1];
        Assert.True(b.GetProperty("toolCalls").GetBoolean());
        Assert.Equal(400_000, b.GetProperty("contextWindow").GetInt32());
        Assert.Equal(10m, b.GetProperty("cost").GetProperty("output").GetDecimal());
        Assert.Equal(["text", "image"], b.GetProperty("inputModalities").EnumerateArray().Select(static value => value.GetString()));
        Assert.Equal(JsonValueKind.Null, models[0].GetProperty("cost").ValueKind);

        // A provider the runtime doesn't compose is not disclosed.
        Assert.Null(await authority.ObserveAsync("provider.models.list", "providers/anthropic/models", "", ApplicationId,
            new ClaimsPrincipal(new ClaimsIdentity()), CancellationToken.None));
    }
}
