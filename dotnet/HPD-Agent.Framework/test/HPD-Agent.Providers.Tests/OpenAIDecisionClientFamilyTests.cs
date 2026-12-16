#pragma warning disable MEAI001 // Decision clients are an experimental Microsoft.Extensions.AI contract.
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Tests;

/// <summary>The OpenAI provider creates the agent's <see cref="ProviderClientFamily.Decision"/> client.</summary>
public sealed class OpenAIDecisionClientFamilyTests
{
    [Fact]
    public async Task OpenAI_DeclaresAndCreatesTheDecisionFamily()
    {
        var config = HPD.Agent.Providers.OpenAI.AgentConfigExtensions.WithOpenAI(
            new AgentConfig { Name = "decider" }, "gpt-5", "openai-test-key");
        config = config with { Clients = config.Clients with { Decision = new DecisionClientConfig
        {
            Provider = config.Clients.Chat!.Provider,
            ModelName = "decision-model"
        } } };

        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity("HPD-Agent.Providers.Tests")
            .AddAgent("decider", config)
            .BuildAsync(CancellationToken.None);
        await using var clients = await runtime.AcquireClientsAsync("decider");

        var decisions = await clients.GetDecisionClientAsync();

        Assert.NotNull(decisions);
        var metadata = Assert.IsType<DecisionClientMetadata>(decisions!.GetService(typeof(DecisionClientMetadata)));
        Assert.Equal("openai", metadata.ProviderName);
        Assert.Equal("decision-model", metadata.DefaultModelId);
        var identity = clients.GetExecutionIdentity(ProviderClientFamily.Decision)!;
        Assert.Equal(("openai", "decision-model"), (identity.ProviderKey, identity.ModelName));
    }

    [Fact]
    public async Task OpenAI_RequiresAModelForDecisions()
    {
        var config = HPD.Agent.Providers.OpenAI.AgentConfigExtensions.WithOpenAI(
            new AgentConfig { Name = "decider" }, "gpt-5", "openai-test-key");
        config = config with { Clients = config.Clients with { Decision = new DecisionClientConfig { Provider = config.Clients.Chat!.Provider } } };

        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var runtime = await new AgentRuntimeBuilder()
                .WithEventApplicationIdentity("HPD-Agent.Providers.Tests")
                .AddAgent("decider", config)
                .BuildAsync(CancellationToken.None);
            await using var clients = await runtime.AcquireClientsAsync("decider");
            await clients.GetDecisionClientAsync();
        });

        Assert.NotNull(failure);
    }
}
