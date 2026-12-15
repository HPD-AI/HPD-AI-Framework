using System;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Generic;
using System.Threading;
using System.Text.Json;
using GenerativeAI;
using GenerativeAI.Core;
using GenerativeAI.Microsoft;
using HPD.Agent;
using HPD.Agent.Providers;
using HPD.Agent.ErrorHandling;
using Microsoft.Extensions.AI;

#pragma warning disable MEAI001 // Decision clients are an experimental Microsoft.Extensions.AI contract.

namespace HPD.Agent.Providers.GoogleAI;

/// <summary>
/// Google AI (Gemini) provider implementation using the Google_GenerativeAI SDK.
/// </summary>
/// <remarks>
/// <para>
/// This provider uses Google's Generative AI SDK:
/// - Google_GenerativeAI for model access
/// - Google_GenerativeAI.Microsoft for IChatClient integration
/// </para>
/// <para>
/// Authentication: API Key (required)
/// </para>
/// </remarks>
[HpdProvider("google-ai", "Google AI (Gemini)")]
[HpdProviderBackend("platform", ProviderAuthenticationKind.ApiKey, IsDefaultBackend = true, IsDefaultAuthentication = true, DefaultSecretKey = "google-ai:ApiKey")]
[HpdProviderFamily(ProviderClientFamily.Chat)]
[HpdProviderFamily(ProviderClientFamily.Decision)]
[HpdProviderFamily(ProviderClientFamily.ModelCatalog, BindsModelToClient = false)]
[HpdProviderPayload(ProviderClientFamily.Chat, ProviderPayloadKind.Configuration, typeof(GoogleAIProviderConfig), typeof(GoogleAIJsonContext))]
[HpdProviderPayload(ProviderClientFamily.Decision, ProviderPayloadKind.Configuration, typeof(GoogleAIProviderConfig), typeof(GoogleAIJsonContext))]
[HpdProviderPayload(ProviderClientFamily.ModelCatalog, ProviderPayloadKind.Configuration, typeof(GoogleAIProviderConfig), typeof(GoogleAIJsonContext))]
[HpdProviderSecretAlias("google-ai:ApiKey", "GOOGLE_API_KEY", "GEMINI_API_KEY", "GOOGLE_AI_API_KEY")]
internal class GoogleAIProvider :
    IProvider,
    IProviderClientFactory<IChatClient>,
    IProviderClientFactory<IDecisionClient>,
    IProviderClientFactory<IModelCatalogClient>,
    IProviderSecretAliasProvider
{
    public string ProviderKey => "google-ai";
    public string DisplayName => "Google AI (Gemini)";

    /// <summary>
    /// Runtime secret aliases (parallel to the <c>[HpdProviderSecretAlias]</c> manifest attribute)
    /// so that explicitly-registered providers can resolve secrets without a generated composition.
    /// </summary>
    public IReadOnlyList<ProviderSecretAliasRegistration> SecretAliases { get; } =
        new ProviderSecretAliasRegistration[]
        {
            new("google-ai:ApiKey", new[] { "GOOGLE_API_KEY", "GEMINI_API_KEY", "GOOGLE_AI_API_KEY" }),
        };

    [UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code", Justification = "Provider properly registers AOT-compatible deserializer in provider module")]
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
        var googleConfig = ReadConfig(config);
        var apiKey = ProviderClientConstructionUtilities.GetRequiredApiKey(context.CredentialBinding);

        string? modelName = config.ModelName;
        if (string.IsNullOrEmpty(modelName))
        {
            throw new InvalidOperationException("For Google AI, the ModelName must be configured.");
        }

        IChatClient finalClient = CreateChatClient(
            apiKey, googleConfig.ApiVersion ?? ApiVersions.v1Beta, googleConfig.ValidateAccessToken, modelName);
        return ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
        {
            Client = finalClient,
            Owner = ProviderClientConstructionUtilities.Own(finalClient)
        });
    }

    /// <summary>Builds the Gemini chat client stack that <see cref="CreateAsync"/> returns.</summary>
    internal static IChatClient CreateChatClient(string apiKey, string apiVersion, bool validateAccessToken, string modelName)
    {
        var platform = new GoogleImageToolResultPlatformAdapter(apiKey, apiVersion, validateAccessToken, modelName);
        var chatClient = new GenerativeAIChatClient(platform, modelName, autoCallFunction: true);
        // One stream is one request: HPD resumes CONTINUATION responses itself, as separately accounted attempts
        // (GoogleContinuationChatClient). The SDK's own resumption would hide extra requests inside one stream.
        chatClient.model.EnableAutomaticContinuation = false;
        return new ImageToolResultChatClient(
                new GoogleJsonSchemaChatClient(
                    new GoogleContinuationChatClient(new GoogleCallIdChatClient(chatClient)), platform.Schemas),
                formatImageResult: platform.FormatImageResult)
            .WithStreamingUsageSemantics(StreamingUsage);
    }

    /// <summary>
    /// <c>GenerativeAIChatClient.GetStreamingResponseAsync</c> (Google_GenerativeAI.Microsoft 4.2.0) yields
    /// <c>ToChatResponseUpdate</c> for every <c>streamGenerateContent</c> chunk, and that adds a
    /// <see cref="UsageContent"/> whenever the chunk has <c>usageMetadata</c>. Gemini sends <c>usageMetadata</c> on
    /// every chunk as running totals for the request, so the latest value replaces the earlier ones.
    /// HPD hands the SDK declarations only, so its automatic function calling never starts a second request
    /// inside one stream, and the SDK's automatic continuation is off, so one stream is exactly one request.
    /// </summary>
    internal static readonly ProviderStreamingUsageSemanticsDeclaration StreamingUsage = new(
        ProviderClientFamily.Chat,
        UsageUpdateSemantics.CumulativeSnapshot,
        "google-ai/Google_GenerativeAI.Microsoft@4.2.0/GenerativeAIChatClient",
        "google-ai-usage-metadata-every-chunk");

    /// <summary>A decision client for the Gemini Decisions API, sent through the SDK's <c>DecisionsClient</c>.</summary>
    ValueTask<ProviderClientConstruction<IDecisionClient>> IProviderClientFactory<IDecisionClient>.CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var config = context.EffectiveConfig;
        var apiKey = ProviderClientConstructionUtilities.GetRequiredApiKey(context.CredentialBinding);
        if (string.IsNullOrEmpty(config.ModelName))
            throw new InvalidOperationException("For Google AI decisions, the ModelName must be configured.");

        var googleConfig = ReadConfig(config);
        var httpClient = context.Services.HttpClientFactory.CreateClient("hpd-provider-google-ai-decisions");
        foreach (var header in config.CustomHeaders)
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);

        var platform = new GoogleAIPlatformAdapter(
            apiKey, googleConfig.ApiVersion ?? ApiVersions.v1Beta, validateAccessToken: googleConfig.ValidateAccessToken);
        IDecisionClient client = new GoogleDecisionClient(
            platform, httpClient, config.ModelName, config.Endpoint, ProviderKey);
        return ValueTask.FromResult(new ProviderClientConstruction<IDecisionClient>
        {
            Client = client,
            Owner = ProviderClientConstructionUtilities.Own(client, httpClient)
        });
    }

    /// <summary>The Gemini API's model catalog, read with <c>models.get</c> and <c>models.list</c>.</summary>
    ValueTask<ProviderClientConstruction<IModelCatalogClient>> IProviderClientFactory<IModelCatalogClient>.CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var config = context.EffectiveConfig;
        var apiKey = ProviderClientConstructionUtilities.GetRequiredApiKey(context.CredentialBinding);
        var httpClient = context.Services.HttpClientFactory.CreateClient("hpd-provider-google-ai-models");
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("x-goog-api-key", apiKey);
        foreach (var header in config.CustomHeaders)
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        return ValueTask.FromResult(new ProviderClientConstruction<IModelCatalogClient>
        {
            Client = new GoogleAIModelCatalogClient(
                httpClient,
                GoogleAIModelCatalogClient.ApiRoot(config.Endpoint, ReadConfig(config).ApiVersion ?? ApiVersions.v1Beta),
                config.Provider.Backend.BackendKey,
                context.Services.TimeProvider),
            Owner = ProviderClientConstructionUtilities.Own(httpClient)
        });
    }

    public IProviderErrorHandler CreateErrorHandler()
    {
        return new GoogleAIErrorHandler();
    }

    public ProviderMetadata GetMetadata()
    {
        return new ProviderMetadata
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            DocumentationUri = new Uri("https://ai.google.dev/docs"),
            Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
            {
                [ProviderClientFamily.Chat] = new()
                {
                    Family = ProviderClientFamily.Chat,
                    Capabilities = new Dictionary<string, object?>
                    {
                        ["SupportsStreaming"] = true,
                        ["SupportsFunctionCalling"] = true,
                        ["SupportsVision"] = true
                    }
                },
                [ProviderClientFamily.Decision] = new()
                {
                    Family = ProviderClientFamily.Decision
                },
                [ProviderClientFamily.ModelCatalog] = new()
                {
                    Family = ProviderClientFamily.ModelCatalog,
                    BindsModelToClient = false
                }
            }
        };
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code", Justification = "Provider properly registers AOT-compatible deserializer in provider module")]
    public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
    {
        var errors = new List<ProviderValidationIssue>();
        var googleConfig = ReadConfig(config);

        // Credential availability is validated by the authentication coordinator during acquisition.
        // This method only validates config structure, not secret resolution.

        if (config.Family != ProviderClientFamily.ModelCatalog && string.IsNullOrEmpty(config.ModelName))
            errors.Add(new ProviderValidationIssue("provider.model_required", "modelName", "Model name is required"));

        if (config.Family is not (ProviderClientFamily.Chat or ProviderClientFamily.Decision or ProviderClientFamily.ModelCatalog))
            errors.Add(new ProviderValidationIssue("provider.family_unsupported", "family", "Google AI supports chat, decisions and its model catalog."));

        return errors.Count > 0
            ? ProviderValidationResult.Failure(errors.ToArray())
            : ProviderValidationResult.Success();
    }

    private static GoogleAIProviderConfig ReadConfig(EffectiveProviderClientConfig config) =>
        config.ProviderConfiguration.CanonicalPayload.IsEmpty
            ? new GoogleAIProviderConfig()
            : JsonSerializer.Deserialize(
                config.ProviderConfiguration.CanonicalPayload.AsSpan(),
                GoogleAIJsonContext.Default.GoogleAIProviderConfig) ?? new GoogleAIProviderConfig();
}
