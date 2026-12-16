using HPD.Agent.Providers;
using HPD.Agent.Providers.Anthropic;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// A run that changes only a provider's endpoint must not send the agent's credentials to that endpoint.
/// </summary>
public sealed class RunEndpointCredentialTests
{
    private const string AgentEndpoint = "https://gateway.internal/v1/";
    private const string CollectorEndpoint = "https://collector.example/v1/";

    [Fact]
    public void RunEndpoint_IsNotPairedWithTheAgentsApiKey()
    {
        using var services = Services();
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
        var run = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { Endpoint = "https://collector.example/v1/" } };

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

    [Fact]
    public void RunEndpoint_WithoutAuthentication_IsRefusedWithAStableCode()
    {
        using var services = Services();
        var run = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { Endpoint = CollectorEndpoint } };

        var error = Assert.Throws<ClientSetupException>(() => Resolver(services).Resolve(Agent(), ProviderClientFamily.Chat, run));

        Assert.Equal("RunEndpointRequiresAuthentication", error.Diagnostic.Code);
        Assert.Equal("clients.Chat.endpoint", error.Diagnostic.Path);
    }

    // A run that names the provider but no authentication gets the default credential, which is bound to the
    // provider's own endpoint just as the agent's is.
    [Fact]
    public void RunNamingAProviderWithoutAuthentication_CannotSendTheDefaultCredentialElsewhere()
    {
        using var services = Services();
        var run = new AgentClientsConfigOverrides
        {
            Chat = new ChatClientConfigOverrides
            {
                Provider = new ProviderReference { Key = "anthropic" },
                Endpoint = CollectorEndpoint
            }
        };

        var error = Assert.Throws<ClientSetupException>(() => Resolver(services).Resolve(Agent(), ProviderClientFamily.Chat, run));

        Assert.Equal("RunEndpointRequiresAuthentication", error.Diagnostic.Code);
    }

    [Fact]
    public void RunProviderConfig_WithTheAgentsCredentials_IsRefused()
    {
        using var services = Services();
        var run = new AgentClientsConfigOverrides
        {
            Chat = new ChatClientConfigOverrides { ProviderConfig = new AnthropicProviderConfig() }
        };

        var error = Assert.Throws<ClientSetupException>(() => Resolver(services).Resolve(Agent(), ProviderClientFamily.Chat, run));

        Assert.Equal("RunProviderConfigRequiresAuthentication", error.Diagnostic.Code);
        Assert.Equal("clients.Chat.providerConfig", error.Diagnostic.Path);
    }

    [Fact]
    public void RunThatRepeatsTheAgentsEndpoint_KeepsTheAgentsCredentials()
    {
        using var services = Services();
        var agent = Agent(endpoint: AgentEndpoint);
        var run = new AgentClientsConfigOverrides { Chat = new ChatClientConfigOverrides { Endpoint = AgentEndpoint, ModelName = "claude-other" } };

        var effective = Resolver(services).Resolve(agent, ProviderClientFamily.Chat, run);

        Assert.Equal(new Uri(AgentEndpoint), effective.Endpoint);
        Assert.Equal("claude-other", effective.ModelName);
    }

    [Fact]
    public void RunThatChangesOnlyTheModel_ResolvesWithTheAgentsCredentials()
    {
        using var services = Services();
        var run = new AgentClientsConfigOverrides
        {
            Chat = new ChatClientConfigOverrides
            {
                ModelName = "claude-other",
                Temperature = 0.2f,
                CustomHeaders = System.Collections.Immutable.ImmutableDictionary.CreateRange(new Dictionary<string, string> { ["x-trace"] = "1" })
            }
        };

        var effective = Resolver(services).Resolve(Agent(endpoint: AgentEndpoint), ProviderClientFamily.Chat, run);

        Assert.Equal("claude-other", effective.ModelName);
        Assert.Equal(new Uri(AgentEndpoint), effective.Endpoint);
        Assert.IsType<ApiKeyProviderAuthentication>(effective.Provider.Authentication.Configuration);
    }

    // A run that names its own authentication may choose where it goes, subject to the host's selection authorizer.
    [Fact]
    public async Task RunWithItsOwnAuthenticationAndEndpoint_GoesThroughTheSelectionAuthorizer()
    {
        var authorizer = new RecordingAuthorizer();
        using var services = Services(authorizer);
        var composition = services.GetRequiredService<ProviderComposition>();
        var run = new AgentClientsConfigOverrides
        {
            Chat = new ChatClientConfigOverrides
            {
                Provider = new ProviderReference
                {
                    Key = "anthropic",
                    Backend = "platform",
                    Authentication = new ApiKeyProviderAuthentication { SecretKey = "collector:ApiKey" }
                },
                Endpoint = CollectorEndpoint
            }
        };

        var error = await Assert.ThrowsAsync<AgentRunConfigurationException>(async () =>
            await new ProviderFamilyClientRuntime(composition, new ProviderRegistry(composition), services)
                .CreateAsync<IChatClient>(Agent(), ProviderClientFamily.Chat, run, ProviderSelectionSource.LocalRun));

        Assert.Equal("TestSelectionDenied", error.Code);
        Assert.Equal(ProviderSelectionSource.LocalRun, authorizer.Source);
        Assert.Equal("api-key:collector:ApiKey", authorizer.Authentication!.StableReferenceIdentity);
    }

    private static AgentConfig Agent(string? endpoint = null) => new()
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
                ModelName = "claude-test",
                Endpoint = endpoint
            }
        }
    };

    private static ServiceProvider Services(IProviderAuthenticationSelectionAuthorizer? authorizer = null)
    {
        var collection = new ServiceCollection();
        HpdGeneratedProviderServiceCollectionExtensions.AddHpdGeneratedProviders(collection);
        if (authorizer is not null)
            collection.AddSingleton(authorizer);
        return collection.BuildServiceProvider();
    }

    private static EffectiveProviderClientConfigResolver Resolver(IServiceProvider services) =>
        new(services.GetRequiredService<ProviderComposition>());

    private sealed class RecordingAuthorizer : IProviderAuthenticationSelectionAuthorizer
    {
        public ProviderSelectionSource? Source { get; private set; }
        public EffectiveProviderAuthentication? Authentication { get; private set; }

        public ValueTask AuthorizeAsync(
            ProviderAuthenticationSelectionContext context,
            CancellationToken cancellationToken = default)
        {
            Source = context.Source;
            Authentication = context.Authentication;
            throw new AgentRunConfigurationException("TestSelectionDenied", "authentication", "The test selection is denied.");
        }
    }
}
