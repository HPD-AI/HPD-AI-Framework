using HPD.Agent.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Tests.Core;

/// <summary>The host default authentication sits between an agent's explicit choice and the backend's declared default.</summary>
public sealed class ProviderAuthenticationDefaultsTests
{
    [Fact]
    public void NoHostDefault_UsesTheDeclaredSecretName()
    {
        var authentication = Resolve(Config("openai", "platform"), defaults: null);

        Assert.Equal("openai:ApiKey", Assert.IsType<ApiKeyProviderAuthentication>(authentication).SecretKey);
    }

    [Fact]
    public void HostDefault_ReplacesTheDeclaredSecretName()
    {
        var defaults = new Defaults(("openai", "platform", new ApiKeyProviderAuthentication { SecretKey = "openai:ApiKey_team_billing" }));

        var authentication = Resolve(Config("openai", "platform"), defaults);

        Assert.Equal("openai:ApiKey_team_billing", Assert.IsType<ApiKeyProviderAuthentication>(authentication).SecretKey);
    }

    [Fact]
    public void ExplicitAuthentication_WinsOverTheHostDefault()
    {
        var defaults = new Defaults(("openai", "platform", new ApiKeyProviderAuthentication { SecretKey = "openai:ApiKey_team_billing" }));
        var config = Config("openai", "platform", new ApiKeyProviderAuthentication { SecretKey = "openai:ApiKey" });

        var authentication = Resolve(config, defaults);

        Assert.Equal("openai:ApiKey", Assert.IsType<ApiKeyProviderAuthentication>(authentication).SecretKey);
    }

    [Fact]
    public void HostDefault_OfAnUnsupportedKind_IsIgnored()
    {
        var defaults = new Defaults(("openai", "platform", new ExternalIdentityProviderAuthentication { CredentialName = "nope" }));

        var authentication = Resolve(Config("openai", "platform"), defaults);

        Assert.Equal("openai:ApiKey", Assert.IsType<ApiKeyProviderAuthentication>(authentication).SecretKey);
    }

    [Fact]
    public void HostDefault_ForAnotherBackend_DoesNotApply()
    {
        var defaults = new Defaults(("openai", "codex", new OAuthProviderAuthentication { AccountId = "work" }));

        var authentication = Resolve(Config("openai", "platform"), defaults);

        Assert.Equal("openai:ApiKey", Assert.IsType<ApiKeyProviderAuthentication>(authentication).SecretKey);
    }

    [Fact]
    public void HostDefault_LetsAnOAuthBackendRunWithoutAnExplicitAccount()
    {
        var config = Config("openai", "codex");
        Assert.Throws<ClientSetupException>(() => Resolve(config, defaults: null));

        var authentication = Resolve(config, new Defaults(("openai", "codex", new OAuthProviderAuthentication { AccountId = "work" })));

        Assert.Equal("work", Assert.IsType<OAuthProviderAuthentication>(authentication).AccountId);
    }

    private static ProviderAuthentication Resolve(AgentConfig config, IProviderAuthenticationDefaults? defaults)
    {
        var services = new ServiceCollection();
        HpdGeneratedProviderServiceCollectionExtensions.AddHpdGeneratedProviders(services);
        using var provider = services.BuildServiceProvider();
        var composition = provider.GetRequiredService<ProviderComposition>();
        return new EffectiveProviderClientConfigResolver(composition, defaults)
            .Resolve(config, ProviderClientFamily.Chat)
            .Provider.Authentication.Configuration;
    }

    private static AgentConfig Config(string provider, string backend, ProviderAuthentication? authentication = null) => new()
    {
        Clients = new AgentClientsConfig
        {
            Chat = new ChatClientConfig
            {
                Provider = new ProviderReference { Key = provider, Backend = backend, Authentication = authentication },
                ModelName = "gpt-test"
            }
        }
    };

    private sealed class Defaults(params (string Provider, string Backend, ProviderAuthentication Value)[] values)
        : IProviderAuthenticationDefaults
    {
        public ProviderAuthentication? GetDefault(string providerKey, string backendKey) =>
            values.FirstOrDefault(value => value.Provider == providerKey && value.Backend == backendKey).Value;
    }
}
