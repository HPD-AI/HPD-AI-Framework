using HPD.Agent.Providers;

namespace HPD.Agent.Providers.Tests;

public sealed class ProviderApiKeyConvenienceOverloadTests
{
    [Fact]
    public void OpenAI_StringLiteralOverload_RegistersRuntimeOnlyAuthentication()
    {
        var apiKey = "openai-literal-that-must-not-enter-config";
        var config = HPD.Agent.Providers.OpenAI.AgentConfigExtensions.WithOpenAI(
            new AgentConfig(), "gpt-5", apiKey);

        AssertRuntimeOnly(config, "openai", "platform");
    }

    [Fact]
    public void OpenAICodex_AuthorsPortableOAuthAccountSelection()
    {
        var config = HPD.Agent.Providers.OpenAI.AgentConfigExtensions.WithOpenAICodex(
            new AgentConfig(), "gpt-5-codex", "personal", "desktop");

        var chat = Assert.IsType<ChatClientConfig>(config.Clients.Chat);
        var provider = Assert.IsType<ProviderReference>(chat.Provider);
        Assert.Equal("openai", provider.Key);
        Assert.Equal("codex", provider.Backend);
        var authentication = Assert.IsType<OAuthProviderAuthentication>(provider.Authentication);
        Assert.Equal("personal", authentication.AccountId);
        Assert.Equal("desktop", authentication.StoreKey);
        Assert.Equal("gpt-5-codex", chat.ModelName);
    }

    [Fact]
    public async Task OpenAICodex_DisconnectedAccountReferenceBuildsWithoutAuthorization()
    {
        var config = HPD.Agent.Providers.OpenAI.AgentConfigExtensions.WithOpenAICodex(
                new AgentConfig(),
                "gpt-5-codex",
                "personal");

        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity("HPD-Agent.Providers.Tests")
            .AddAgent("codex", config)
            .BuildAsync(CancellationToken.None);
        var agent = await runtime.GetAgentAsync("codex");

        Assert.NotNull(agent);
    }

    [Fact]
    public void Groq_StringLiteralOverload_CannotBindAsEndpoint()
    {
        var apiKey = "groq-literal-that-must-not-be-an-endpoint";
        var config = HPD.Agent.Providers.Groq.AgentConfigExtensions.WithGroq(
            new AgentConfig(), "llama-3.3-70b-versatile", apiKey);

        AssertRuntimeOnly(config, "groq", null);
        Assert.Null(config.Clients.Chat!.Endpoint);
    }

    [Fact]
    public void AzureAI_LiteralOverload_PreservesBackendAndEndpoint()
    {
        var config = HPD.Agent.Providers.AzureAI.AgentConfigExtensions.WithAzureAI(
            new AgentConfig(), "https://example.openai.azure.com", "deployment", "azure-literal");

        AssertRuntimeOnly(config, "azure-ai", "azure");
        Assert.Equal("https://example.openai.azure.com", config.Clients.Chat!.Endpoint);
    }

    [Fact]
    public void OpenRouter_LiteralOverload_UsesCanonicalSelection()
    {
        var config = HPD.Agent.Providers.OpenRouter.AgentConfigExtensions.WithOpenRouter(
            new AgentConfig(), "deepseek/deepseek-v4-pro", "openrouter-literal");

        AssertRuntimeOnly(config, "openrouter", "platform");
    }

    [Fact]
    public void GenericProvider_LiteralOverload_RegistersRuntimeOnlyAuthentication()
    {
        var config = new AgentConfig()
            .WithProvider("custom-provider", "custom-model", "custom-literal");

        AssertRuntimeOnly(config, "custom-provider", null);
    }

    [Fact]
    public void GenericProvider_AuthenticationOverload_PreservesAuthenticationSelection()
    {
        var authentication = new OAuthProviderAuthentication
        {
            AccountId = "custom-account",
            Scopes = ["custom.scope"]
        };

        var config = new AgentConfig()
            .WithProvider("custom-provider", "custom-model", authentication);

        var selection = Assert.IsType<ProviderReference>(config.Clients.Chat!.Provider);
        Assert.Same(authentication, selection.Authentication);
    }

    [Fact]
    public void RunConfig_GenericProvider_UsesPortableAuthenticationReference()
    {
        var runConfig = new AgentRunConfig()
            .WithProvider("custom-provider", "custom-model");

        var chat = Assert.IsType<ChatClientConfigOverrides>(runConfig.Clients.Chat.GetValueOrDefault());
        var selection = Assert.IsType<ProviderReference>(chat.Provider.GetValueOrDefault());
        Assert.Equal("custom-provider", selection.Key);
        var authentication = Assert.IsType<ApiKeyProviderAuthentication>(selection.Authentication);
        Assert.Equal("custom-provider:ApiKey", authentication.SecretKey);
    }

    [Fact]
    public void RunConfig_GenericProvider_RejectsRuntimeLiteralRegistration()
    {
        var authentication = new ExplicitApiKeyProviderAuthentication
        {
            RuntimeRegistrationName = "runtime-only"
        };

        var exception = Assert.Throws<ArgumentException>(() =>
            new AgentRunConfig().WithProvider("custom-provider", "custom-model", authentication));

        Assert.Equal("authentication", exception.ParamName);
    }

    private static void AssertRuntimeOnly(AgentConfig config, string provider, string? backend)
    {
        var selection = Assert.IsType<ProviderReference>(config.Clients.Chat!.Provider);
        Assert.Equal(provider, selection.Key);
        Assert.Equal(backend, selection.Backend);
        var authentication = Assert.IsType<ExplicitApiKeyProviderAuthentication>(selection.Authentication);
        Assert.False(string.IsNullOrWhiteSpace(authentication.RuntimeRegistrationName));
        Assert.False(authentication.Literal.IsEmpty, "the literal travels with the definition until the runtime registers it");
        var portable = Assert.Throws<AgentRunConfigurationException>(() => config.ToPortable());
        Assert.Equal("clients.Chat.provider.authentication", portable.Path);
    }
}
