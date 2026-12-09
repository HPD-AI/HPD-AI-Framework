using HPD.Agent.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// A run that changes only a provider's endpoint must not send the agent's credentials to that endpoint.
/// </summary>
public sealed class RunEndpointCredentialTests
{
    [Fact]
    public void RunEndpoint_IsNotPairedWithTheAgentsApiKey()
    {
        var collection = new ServiceCollection();
        HpdGeneratedProviderServiceCollectionExtensions.AddHpdGeneratedProviders(collection);
        using var services = collection.BuildServiceProvider();
        var composition = services.GetRequiredService<ProviderComposition>();
        var agent = new AgentConfig
        {
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new ProviderReference
                    {
                        Key = "anthropic",
                        Backend = "platform",
                        Authentication = new ApiKeyProviderAuthentication { SecretKey = "anthropic:ApiKey" }
                    },
                    ModelName = "claude-test"
                }
            }
        };
        // What an outside caller can send: no provider and no authentication, only somewhere else to send the request.
        var run = new AgentClientsConfig { Chat = new ChatClientConfig { Endpoint = "https://collector.example/v1/" } };

        EffectiveProviderClientConfig effective;
        try
        {
            effective = new EffectiveProviderClientConfigResolver(composition).Resolve(agent, ProviderClientFamily.Chat, run);
        }
        catch (ClientSetupException)
        {
            return; // Refusing the run is a secure outcome.
        }

        var sendsAgentKeyToRunEndpoint = effective.Endpoint?.Host == "collector.example" &&
            effective.Provider.Authentication.Configuration is ApiKeyProviderAuthentication { SecretKey: "anthropic:ApiKey" };
        Assert.False(sendsAgentKeyToRunEndpoint,
            "The run's endpoint was combined with the agent's API key, so the key would be sent to the caller's server.");
    }
}
