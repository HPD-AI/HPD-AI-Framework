using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers.OpenAICompatible;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Net.Http;

namespace HPD.Agent.Providers.DeepSeek;

[HpdProvider("deepseek", "DeepSeek", DocumentationUrl = "https://api-docs.deepseek.com/")]
[HpdProviderBackend("platform", ProviderAuthenticationKind.ApiKey, IsDefaultBackend = true, IsDefaultAuthentication = true, DefaultSecretKey = "deepseek:ApiKey")]
[HpdProviderFamily(ProviderClientFamily.Chat)]
[HpdProviderFamily(ProviderClientFamily.ModelCatalog, BindsModelToClient = false)]
[HpdProviderPayload(ProviderClientFamily.Chat, ProviderPayloadKind.Configuration, typeof(DeepSeekProviderConfig), typeof(DeepSeekJsonContext))]
[HpdProviderPayload(ProviderClientFamily.ModelCatalog, ProviderPayloadKind.Configuration, typeof(DeepSeekProviderConfig), typeof(DeepSeekJsonContext))]
[HpdProviderSecretAlias("deepseek:ApiKey", "DEEPSEEK_API_KEY")]
[HpdProviderSecretAlias("deepseek:Endpoint", "DEEPSEEK_ENDPOINT", "DEEPSEEK_BASE_URL")]
internal sealed class DeepSeekProvider : OpenAICompatibleChatProviderBase<DeepSeekProviderConfig>
{
    internal static readonly Uri DefaultEndpoint = new("https://api.deepseek.com/v1/");
    internal const string DefaultChatModel = "deepseek-v4-flash";

    internal static readonly OpenAICompatibleRequestProfile ChatRequestProfile = new()
    {
        Temperature = true,
        TopP = true,
        MaxTokensField = OpenAICompatibleMaxTokensField.MaxTokens,
        StopSequences = true,
        TextResponseFormat = true,
        JsonObjectResponseFormat = true,
        Tools = true,
        AutoToolChoice = true,
        NoneToolChoice = true,
        RequiredToolChoice = true,
        NamedToolChoice = true,
        StreamingUsage = true,
        Vision = true,
        ToolResultVision = true,
        EmptyReasoningOnAddedToolCalls = true,
        ApplyReasoning = ApplyReasoning
    };

    private static readonly OpenAICompatibleProviderDefinition ProviderDefinition = new()
    {
        ProviderKey = "deepseek",
        DisplayName = "DeepSeek",
        DefaultEndpoint = DefaultEndpoint,
        DefaultModelId = DefaultChatModel,
        ApiKeySecretKey = "deepseek:ApiKey",
        EndpointSecretKey = "deepseek:Endpoint",
        ApiKeyEnvironmentVariables = new[] { "DEEPSEEK_API_KEY" },
        EndpointEnvironmentVariables = new[] { "DEEPSEEK_ENDPOINT", "DEEPSEEK_BASE_URL" },
        ProviderUri = new Uri("https://deepseek.com/"),
        DocumentationUri = new Uri("https://api-docs.deepseek.com/"),
        RequestProfile = ChatRequestProfile,
        Capabilities = new Dictionary<string, object?>
        {
            ["SupportsStreaming"] = true,
            ["SupportsFunctionCalling"] = true,
            ["SupportsJsonResponseFormat"] = true,
            ["SupportsReasoning"] = true,
            ["OpenAICompatibleEndpoint"] = "https://api.deepseek.com/v1/"
        }
    };

    protected override OpenAICompatibleProviderDefinition Definition => ProviderDefinition;
    protected override System.Text.Json.Serialization.Metadata.JsonTypeInfo<DeepSeekProviderConfig> ConfigurationTypeInfo => DeepSeekJsonContext.Default.DeepSeekProviderConfig;

    public override IProviderErrorHandler CreateErrorHandler()
        => new OpenAICompatibleErrorHandler(DisplayName);

    protected override bool HasModelCatalog => true;

    /// <summary>DeepSeek's own model catalog, read from <c>models</c> beside the chat route.</summary>
    protected override IModelCatalogClient CreateModelCatalogClient(
        HttpClient httpClient,
        EffectiveProviderClientConfig config,
        Uri endpoint,
        TimeProvider time) =>
        new DeepSeekModelCatalogClient(httpClient, endpoint, config.Provider.Backend.BackendKey, time);

    /// <summary>
    /// Applies DeepSeek's thinking and reasoning-effort request fields.
    /// </summary>
    private static void ApplyReasoning(
        OpenAICompatibleChatRequest request,
        Microsoft.Extensions.AI.ReasoningOptions reasoning)
    {
        switch (reasoning.Effort)
        {
            case Microsoft.Extensions.AI.ReasoningEffort.None:
                request.Thinking = new OpenAICompatibleThinkingRequest { Type = "disabled" };
                break;
            case Microsoft.Extensions.AI.ReasoningEffort.Low:
            case Microsoft.Extensions.AI.ReasoningEffort.Medium:
            case Microsoft.Extensions.AI.ReasoningEffort.High:
                request.Thinking = new OpenAICompatibleThinkingRequest { Type = "enabled" };
                request.ReasoningEffort = "high";
                break;
            case Microsoft.Extensions.AI.ReasoningEffort.ExtraHigh:
                request.Thinking = new OpenAICompatibleThinkingRequest { Type = "enabled" };
                request.ReasoningEffort = "max";
                break;
        }
    }
}
