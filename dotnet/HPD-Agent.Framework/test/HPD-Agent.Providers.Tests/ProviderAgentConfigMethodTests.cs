using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Anthropic = HPD.Agent.Providers.Anthropic;
using Bedrock = HPD.Agent.Providers.Bedrock;
using Groq = HPD.Agent.Providers.Groq;
using HuggingFace = HPD.Agent.Providers.HuggingFace;
using Ollama = HPD.Agent.Providers.Ollama;
using OpenAI = HPD.Agent.Providers.OpenAI;

namespace HPD.Agent.Providers.Tests;

/// <summary>
/// The provider shorthands on <see cref="AgentConfig"/> write portable definition data: the provider reference, its
/// authentication selection, and the typed provider options. Runtime-wide authentication mechanics are registered on
/// the runtime builder.
/// </summary>
public sealed class ProviderAgentConfigMethodTests
{
    private static string Portable(AgentConfig config) =>
        HpdAgentConfigSerializer.Serialize(
            AgentConfigCopies.PortablePart(config),
            ProviderCompositionHost.Current ?? throw new InvalidOperationException("No generated provider composition is loaded."));

    private static AgentConfig RoundTrip(AgentConfig config) =>
        HpdAgentConfigSerializer.Deserialize(
            Portable(config),
            ProviderCompositionHost.Current ?? throw new InvalidOperationException("No generated provider composition is loaded."))!;

    [Fact]
    public void Anthropic_ShorthandAndRequestOptions_WritePortableDefinitionData()
    {
        var config = Anthropic.AgentConfigExtensions.WithAnthropicChatRequestOptions(
            Anthropic.AgentConfigExtensions.WithAnthropic(new AgentConfig(), "claude-test"),
            options => options.ThinkingBudgetTokens = 2048);

        Assert.Equal(Portable(config), Portable(RoundTrip(config)));
        Assert.Equal("anthropic", config.Clients.Chat!.Provider!.Key);
        Assert.Equal("claude-test", config.Clients.Chat.ModelName);
        Assert.Equal(2048, Assert.IsType<Anthropic.AnthropicChatRequestOptions>(config.Clients.Chat.ProviderOptions).ThinkingBudgetTokens);
        Assert.Equal("anthropic:ApiKey",
            Assert.IsType<ApiKeyProviderAuthentication>(config.Clients.Chat.Provider.Authentication).SecretKey);
    }

    [Fact]
    public void Ollama_ShorthandAndRequestOptions_WritePortableDefinitionData()
    {
        var config = Ollama.AgentConfigExtensions.WithOllamaChatRequestOptions(
            Ollama.AgentConfigExtensions.WithOllama(new AgentConfig(), "llama-test", "http://localhost:1234"),
            options => options.KeepAlive = "5m");

        Assert.Equal(Portable(config), Portable(RoundTrip(config)));
        Assert.Equal("http://localhost:1234", config.Clients.Chat!.Endpoint);
        Assert.Equal("5m", Assert.IsType<Ollama.OllamaChatRequestOptions>(config.Clients.Chat.ProviderOptions).KeepAlive);
    }

    [Fact]
    public void OpenAI_Shorthands_WritePortableDefinitionData()
    {
        var config = OpenAI.AgentConfigExtensions.WithOpenAI(new AgentConfig(), "gpt-test", configure: null);
        Assert.Equal(Portable(config), Portable(RoundTrip(config)));
        Assert.Equal("openai", config.Clients.Chat!.Provider!.Key);

        var codexConfig = OpenAI.AgentConfigExtensions.WithOpenAICodex(new AgentConfig(), "gpt-codex", "personal", "desktop");
        Assert.Equal(Portable(codexConfig), Portable(RoundTrip(codexConfig)));
        Assert.Equal("codex", codexConfig.Clients.Chat!.Provider!.Backend);
    }

    [Fact]
    public void Groq_Shorthand_WritesPortableDefinitionData()
    {
        var config = Groq.AgentConfigExtensions.WithGroq(new AgentConfig(), "llama-groq");

        Assert.Equal(Portable(config), Portable(RoundTrip(config)));
        Assert.Equal("groq", config.Clients.Chat!.Provider!.Key);
    }

    [Fact]
    public void Bedrock_DefinitionNamesTheExternalIdentity_WhoseRegistrationIsRuntimeWide()
    {
        var config = Bedrock.AgentConfigExtensions.WithBedrock(new AgentConfig(), "anthropic.claude", "us-east-1", "aws-named");

        Assert.Equal(Portable(config), Portable(RoundTrip(config)));
        Assert.Equal("aws-named",
            Assert.IsType<ExternalIdentityProviderAuthentication>(config.Clients.Chat!.Provider!.Authentication).CredentialName);
    }

    [Fact]
    public void HuggingFaceOAuth_DefinitionIsPortable_AndTheStrategyIsRegisteredOnTheRuntime()
    {
        using var http = new HttpClient();
        var config = HuggingFace.AgentConfigExtensions.WithHuggingFaceOAuth(
            new AgentConfig(), "hf-model", "personal", "store", "https://hf.example.test");
        var runtime = HuggingFace.AgentRuntimeBuilderExtensions.WithHuggingFaceOAuth(
            new AgentRuntimeBuilder(), "client-id", http);

        Assert.Equal(Portable(config), Portable(RoundTrip(config)));
        Assert.Equal("personal",
            Assert.IsType<OAuthProviderAuthentication>(config.Clients.Chat!.Provider!.Authentication).AccountId);
        Assert.NotNull(runtime);
    }
}
