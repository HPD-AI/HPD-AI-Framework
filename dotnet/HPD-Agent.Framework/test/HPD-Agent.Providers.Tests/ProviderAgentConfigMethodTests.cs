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
/// The provider shorthands on <see cref="AgentConfig"/> write the same definition as the builder shorthands of the
/// same name.
/// </summary>
public sealed class ProviderAgentConfigMethodTests
{
    private static string Portable(AgentConfig config) =>
        HpdAgentConfigSerializer.Serialize(
            AgentConfigCopies.PortablePart(config),
            ProviderCompositionHost.Current ?? throw new InvalidOperationException("No generated provider composition is loaded."));

    [Fact]
    public void Anthropic_ShorthandAndRequestOptions_MatchTheBuilder()
    {
        var builder = Anthropic.AgentBuilderExtensions.WithAnthropicChatRequestOptions(
            Anthropic.AgentBuilderExtensions.WithAnthropic(new AgentBuilder(), "claude-test"),
            options => options.ThinkingBudgetTokens = 2048);
        var config = Anthropic.AgentConfigExtensions.WithAnthropicChatRequestOptions(
            Anthropic.AgentConfigExtensions.WithAnthropic(new AgentConfig(), "claude-test"),
            options => options.ThinkingBudgetTokens = 2048);

        Assert.Equal(Portable(builder.Config), Portable(config));
        Assert.Equal("anthropic", config.Clients.Chat!.Provider!.Key);
        Assert.Equal("anthropic:ApiKey",
            Assert.IsType<ApiKeyProviderAuthentication>(config.Clients.Chat.Provider.Authentication).SecretKey);
    }

    [Fact]
    public void Ollama_ShorthandAndRequestOptions_MatchTheBuilder()
    {
        var builder = Ollama.AgentBuilderExtensions.WithOllamaChatRequestOptions(
            Ollama.AgentBuilderExtensions.WithOllama(new AgentBuilder(), "llama-test", "http://localhost:1234"),
            options => options.KeepAlive = "5m");
        var config = Ollama.AgentConfigExtensions.WithOllamaChatRequestOptions(
            Ollama.AgentConfigExtensions.WithOllama(new AgentConfig(), "llama-test", "http://localhost:1234"),
            options => options.KeepAlive = "5m");

        Assert.Equal(Portable(builder.Config), Portable(config));
        Assert.Equal("http://localhost:1234", config.Clients.Chat!.Endpoint);
    }

    [Fact]
    public void OpenAI_ShorthandsMatchTheBuilder()
    {
        var builder = OpenAI.AgentBuilderExtensions.WithOpenAI(new AgentBuilder(), "gpt-test", configure: null);
        var config = OpenAI.AgentConfigExtensions.WithOpenAI(new AgentConfig(), "gpt-test", configure: null);
        Assert.Equal(Portable(builder.Config), Portable(config));

        var codexBuilder = OpenAI.AgentBuilderExtensions.WithOpenAICodex(new AgentBuilder(), "gpt-codex", "personal", "desktop");
        var codexConfig = OpenAI.AgentConfigExtensions.WithOpenAICodex(new AgentConfig(), "gpt-codex", "personal", "desktop");
        Assert.Equal(Portable(codexBuilder.Config), Portable(codexConfig));
    }

    [Fact]
    public void Groq_ShorthandMatchesTheBuilder()
    {
        var builder = Groq.AgentBuilderExtensions.WithGroq(new AgentBuilder(), "llama-groq");
        var config = Groq.AgentConfigExtensions.WithGroq(new AgentConfig(), "llama-groq");

        Assert.Equal(Portable(builder.Config), Portable(config));
        Assert.Equal("groq", config.Clients.Chat!.Provider!.Key);
    }

    [Fact]
    public void Bedrock_DefinitionMatchesTheBuilder_WhoseCredentialRegistrationIsRuntimeWide()
    {
        var builder = Bedrock.AgentBuilderExtensions.WithBedrock(new AgentBuilder(), "anthropic.claude", "us-east-1", "aws-named");
        var config = Bedrock.AgentConfigExtensions.WithBedrock(new AgentConfig(), "anthropic.claude", "us-east-1", "aws-named");

        Assert.Equal(Portable(builder.Config), Portable(config));
        Assert.Equal("aws-named",
            Assert.IsType<ExternalIdentityProviderAuthentication>(config.Clients.Chat!.Provider!.Authentication).CredentialName);
    }

    [Fact]
    public void HuggingFaceOAuth_DefinitionMatchesTheBuilder_WhoseStrategyIsRuntimeWide()
    {
        using var http = new HttpClient();
        var builder = HuggingFace.AgentBuilderExtensions.WithHuggingFaceOAuth(
            new AgentBuilder(), "hf-model", "personal", "client-id", http, "store", "https://hf.example.test");
        var config = HuggingFace.AgentConfigExtensions.WithHuggingFaceOAuth(
            new AgentConfig(), "hf-model", "personal", "store", "https://hf.example.test");

        Assert.Equal(Portable(builder.Config), Portable(config));
    }
}
