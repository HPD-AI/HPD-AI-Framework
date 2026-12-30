using System;
using System.Collections.Generic;
using System.Threading;
using Anthropic;
using Anthropic.Core;
using HPD.Agent;
using HPD.Agent.Providers;
using HPD.Agent.ErrorHandling;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Anthropic;

[HpdProvider("anthropic", "Anthropic (Claude)", DocumentationUrl = "https://docs.anthropic.com/")]
[HpdProviderBackend("platform", ProviderAuthenticationKind.ApiKey, IsDefaultBackend = true, IsDefaultAuthentication = true, DefaultSecretKey = "anthropic:ApiKey")]
[HpdProviderFamily(ProviderClientFamily.Chat)]
[HpdProviderFamily(ProviderClientFamily.ModelCatalog, BindsModelToClient = false)]
[HpdProviderPayload(
    ProviderClientFamily.Chat,
    ProviderPayloadKind.Configuration,
    typeof(AnthropicProviderConfig),
    typeof(AnthropicJsonContext))]
[HpdProviderPayload(
    ProviderClientFamily.Chat,
    ProviderPayloadKind.OperationOptions,
    typeof(AnthropicChatRequestOptions),
    typeof(AnthropicJsonContext))]
[HpdProviderPayload(
    ProviderClientFamily.ModelCatalog,
    ProviderPayloadKind.Configuration,
    typeof(AnthropicProviderConfig),
    typeof(AnthropicJsonContext))]
[HpdProviderSecretAlias("anthropic:ApiKey", "ANTHROPIC_API_KEY")]
internal class AnthropicProvider :
    IProvider,
    IProviderClientFactory<IChatClient>,
    IProviderClientFactory<IModelCatalogClient>,
    IProviderSecretAliasProvider
{
    public string ProviderKey => "anthropic";
    public string DisplayName => "Anthropic (Claude)";

    /// <summary>
    /// Runtime secret aliases (parallel to the <c>[HpdProviderSecretAlias]</c> manifest attribute)
    /// so that explicitly-registered providers can resolve secrets without a generated composition.
    /// </summary>
    public IReadOnlyList<ProviderSecretAliasRegistration> SecretAliases { get; } =
        new ProviderSecretAliasRegistration[]
        {
            new("anthropic:ApiKey", new[] { "ANTHROPIC_API_KEY" }),
        };

    public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return ProviderClientCredentialBinding.ConstructionTime;
    }

    public ValueTask<ProviderClientConstruction<IChatClient>> CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var config = context.EffectiveConfig;
        var apiKey = ProviderClientConstructionUtilities.GetRequiredApiKey(context.CredentialBinding);

        // Create the official Anthropic client
        var anthropicClient = new AnthropicClient(new ClientOptions
        {
            ApiKey = apiKey,
            BaseUrl = config.Endpoint?.AbsoluteUri ?? "https://api.anthropic.com",
            Handlers = [new AnthropicThinkingBindingHandler()]
        });

        const int maxTokens = 4096;
        var modelName = config.ModelName
            ?? throw new InvalidOperationException("The Anthropic provider requires a model name.");
        IChatClient configured = CreateChatClient(anthropicClient, modelName, maxTokens);
        return ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
        {
            Client = configured,
            Owner = ProviderClientConstructionUtilities.Own(configured)
        });
    }

    /// <summary>Anthropic's own model catalog, read from <c>/v1/models</c>.</summary>
    ValueTask<ProviderClientConstruction<IModelCatalogClient>> IProviderClientFactory<IModelCatalogClient>.CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var config = context.EffectiveConfig;
        var apiKey = ProviderClientConstructionUtilities.GetRequiredApiKey(context.CredentialBinding);
        var httpClient = context.Services.HttpClientFactory.CreateClient("hpd-provider-anthropic-models");
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("x-api-key", apiKey);
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        foreach (var header in config.CustomHeaders)
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        return ValueTask.FromResult(new ProviderClientConstruction<IModelCatalogClient>
        {
            Client = new AnthropicModelCatalogClient(
                httpClient,
                config.Endpoint ?? new Uri("https://api.anthropic.com"),
                config.Provider.Backend.BackendKey,
                context.Services.TimeProvider),
            Owner = ProviderClientConstructionUtilities.Own(httpClient)
        });
    }

    /// <summary>Builds the chat client stack that <see cref="CreateAsync"/> returns.</summary>
    internal static IChatClient CreateChatClient(IAnthropicClient anthropicClient, string modelName, int maxTokens) =>
        // Configured last, on the messages as they are sent: a cache mark goes on their last content.
        new ImageToolResultChatClient(new ReasoningHistoryChatClient(
            new AnthropicConfiguredChatClient(anthropicClient.AsIChatClient(modelName, maxTokens), modelName, maxTokens),
            keepSigned: true)).WithStreamingUsageSemantics(StreamingUsage);

    /// <summary>
    /// The SDK's <c>AnthropicChatClient.GetStreamingResponseAsync</c> (Anthropic 12.59.0) folds the wire's
    /// <c>message_start</c> input usage and <c>message_delta</c> cumulative output usage into one
    /// <see cref="UsageContent"/> yielded after the event loop.
    /// </summary>
    internal static readonly ProviderStreamingUsageSemanticsDeclaration StreamingUsage = new(
        ProviderClientFamily.Chat,
        UsageUpdateSemantics.FinalOnly,
        "anthropic/Anthropic@12.59.0/AnthropicChatClient",
        "anthropic-message-start-delta-folded");

    public IProviderErrorHandler CreateErrorHandler()
    {
        return new AnthropicErrorHandler();
    }

    public ProviderMetadata GetMetadata()
    {
        return new ProviderMetadata
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            DocumentationUri = new Uri("https://docs.anthropic.com/"),
            Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
            {
                [ProviderClientFamily.Chat] = new()
                {
                    Family = ProviderClientFamily.Chat,
                    Capabilities = new Dictionary<string, object?>
                    {
                        ["SupportsStreaming"] = true,
                        ["SupportsFunctionCalling"] = true,
                        ["SupportsVision"] = true,
                        ["DefaultMetadataWindow"] = 200000
                    }
                },
                [ProviderClientFamily.ModelCatalog] = new()
                {
                    Family = ProviderClientFamily.ModelCatalog,
                    BindsModelToClient = false
                }
            }
        };
    }

    public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
    {
        if (config.Family is not (ProviderClientFamily.Chat or ProviderClientFamily.ModelCatalog))
            return ProviderValidationResult.Failure(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig", "Anthropic supports only chat and its model catalog."));
        if (config.Family == ProviderClientFamily.Chat && string.IsNullOrWhiteSpace(config.ModelName))
            return ProviderValidationResult.Failure(new ProviderValidationIssue("provider.model_required", "modelName", "Model name is required"));

        return ProviderValidationResult.Success();
    }
}
