#pragma warning disable AOAI001 // AzureOpenAIClientOptions default headers/query parameters are experimental SDK options

using System;
using System.Collections.Generic;
using System.ClientModel.Primitives;
using System.Text.Json;
using System.Threading;
using Azure;
using Azure.AI.OpenAI;
using Azure.AI.Projects;
using Azure.Core;
using HPD.Agent;
using HPD.Agent.Providers;
using HPD.Agent.ErrorHandling;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.AzureAI;

/// <summary>
/// Azure AI Projects provider implementation using Azure.AI.Projects SDK.
/// Supports Azure AI Foundry endpoints with OAuth/Entra ID authentication.
/// </summary>
/// <remarks>
/// <para>
/// This provider uses Microsoft's modern Azure AI stack:
/// - Azure.AI.Projects for project client management
/// - Azure.AI.OpenAI for chat completions
/// - Azure.Identity for DefaultAzureCredential (OAuth/Entra ID)
/// - Microsoft.Extensions.AI.OpenAI for IChatClient integration
/// </para>
/// <para>
/// Supports Azure AI Foundry/Projects endpoints: https://*.services.ai.azure.com/api/projects/*
/// Also supports direct Azure OpenAI-compatible endpoints.
/// </para>
/// <para>
/// Authentication methods:
/// 1. DefaultAzureCredential (recommended) - OAuth/Entra ID authentication
/// 2. API Key - For endpoints that support key-based authentication
/// </para>
/// </remarks>
[HpdProvider("azure-ai", "Azure AI (Projects)")]
[HpdProviderBackend("azure", ProviderAuthenticationKind.ApiKey, IsDefaultBackend = true, DefaultSecretKey = "azure-ai:ApiKey")]
[HpdProviderBackend("azure", ProviderAuthenticationKind.ExternalIdentity, IsDefaultAuthentication = true)]
[HpdProviderFamily(ProviderClientFamily.Chat)]
[HpdProviderPayload(ProviderClientFamily.Chat, ProviderPayloadKind.Configuration, typeof(AzureAIProviderConfig), typeof(AzureAIJsonContext))]
[HpdProviderSecretAlias("azure-ai:ApiKey", "AZURE_AI_API_KEY")]
[HpdProviderSecretAlias("azure-ai:Endpoint", "AZURE_AI_ENDPOINT")]
internal class AzureAIProvider : IProvider, IProviderClientFactory<IChatClient>, IProviderSecretAliasProvider
{
    public string ProviderKey => "azure-ai";
    public string DisplayName => "Azure AI (Projects)";

    /// <summary>
    /// Runtime secret aliases (parallel to the <c>[HpdProviderSecretAlias]</c> manifest attribute)
    /// so that explicitly-registered providers can resolve secrets without a generated composition.
    /// </summary>
    public IReadOnlyList<ProviderSecretAliasRegistration> SecretAliases { get; } =
        new ProviderSecretAliasRegistration[]
        {
            new("azure-ai:ApiKey", new[] { "AZURE_AI_API_KEY" }),
            new("azure-ai:Endpoint", new[] { "AZURE_AI_ENDPOINT" }),
        };

    /// <inheritdoc />
    public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return ProviderClientCredentialBinding.ConstructionTime;
    }

    /// <inheritdoc />
    public ValueTask<ProviderClientConstruction<IChatClient>> CreateAsync(
        ProviderClientConstructionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var config = context.EffectiveConfig;
        var endpointUri = config.Endpoint ?? throw new InvalidOperationException(
            "Azure AI requires an explicit endpoint in provider configuration.");

        string? modelName = config.ModelName;
        if (string.IsNullOrEmpty(modelName))
        {
            throw new InvalidOperationException("For AzureAI, the ModelName (deployment name) must be configured.");
        }

        // Get typed config
        var azureConfig = config.ProviderConfiguration.CanonicalPayload.IsEmpty ? null :
            JsonSerializer.Deserialize(config.ProviderConfiguration.CanonicalPayload.AsSpan(), AzureAIJsonContext.Default.AzureAIProviderConfig);

        // Create chat client based on endpoint type
        IChatClient chatClient;
        var credential = context.CredentialBinding is ProviderCredentialBindingContext.ConstructionTime construction
            ? construction.Lease.Credential
            : throw new InvalidOperationException("Azure AI requires a construction credential lease.");

        // Check if this is an Azure AI Projects endpoint
        if (endpointUri.Host.EndsWith("services.ai.azure.com", StringComparison.OrdinalIgnoreCase) &&
            endpointUri.AbsolutePath.Contains("/api/projects/", StringComparison.OrdinalIgnoreCase))
        {
            // Azure AI Projects endpoint - only supports OAuth (DefaultAzureCredential)
            // For Azure AI Foundry, API keys are not supported - must use OAuth
            if (credential is not ProviderCredential.ExternalIdentity external)
            {
                throw new InvalidOperationException(
                    "Azure AI Foundry/Projects endpoints require OAuth authentication. " +
                    "Select a registered external identity for this backend.");
            }
            if (external.Lease.Credential is not TokenCredential tokenCredential)
                throw new InvalidOperationException("The selected Azure AI external identity is not an Azure.Core.TokenCredential.");
            chatClient = CreateProjectsChatClient(endpointUri, modelName, tokenCredential, azureConfig);
        }
        else
        {
            // Traditional Azure OpenAI endpoint - supports both auth methods
            if (credential is ProviderCredential.ExternalIdentity external)
            {
                if (external.Lease.Credential is not TokenCredential tokenCredential)
                    throw new InvalidOperationException("The selected Azure AI external identity is not an Azure.Core.TokenCredential.");
                chatClient = CreateAzureOpenAIChatClient(endpointUri, modelName, tokenCredential, azureConfig);
            }
            else if (credential is ProviderCredential.ApiKey apiKey)
            {
                chatClient = CreateAzureOpenAIChatClientWithKey(endpointUri, modelName, apiKey.Value.Value.ToString(), azureConfig);
            }
            else throw new InvalidOperationException("Azure AI requires API-key or external-identity authentication.");
        }

        chatClient = new ImageToolResultChatClient(chatClient, supportsImages: false)
            .WithStreamingUsageSemantics(StreamingUsage);

        return ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
        {
            Client = chatClient,
            Owner = ProviderClientConstructionUtilities.Own(chatClient)
        });
    }

    /// <summary>
    /// Every backend is Microsoft.Extensions.AI.OpenAI 11.1.0's <c>OpenAIChatClient</c> (Chat Completions), which adds
    /// a <see cref="UsageContent"/> to each streamed update whose <c>ChatTokenUsage</c> is set. The usage object is
    /// the request's totals (Azure sends it on the final chunk), so a later value replaces an earlier one.
    /// </summary>
    internal static readonly ProviderStreamingUsageSemanticsDeclaration StreamingUsage = new(
        ProviderClientFamily.Chat,
        UsageUpdateSemantics.CumulativeSnapshot,
        "azure-ai/Microsoft.Extensions.AI.OpenAI@11.1.0/OpenAIChatClient",
        "openai-chat-completions-usage-chunk");

    private static IChatClient CreateProjectsChatClient(
        Uri projectEndpoint,
        string modelName,
        TokenCredential credential,
        AzureAIProviderConfig? config)
    {
        // Create AIProjectClient
        var projectClient = new AIProjectClient(projectEndpoint, credential, CreateProjectClientOptions(config));

        // Get the Azure OpenAI connection from the project
        var connectionId = string.IsNullOrWhiteSpace(config?.OpenAIConnectionId)
            ? typeof(AzureOpenAIClient).FullName!
            : config.OpenAIConnectionId;
        var connection = projectClient.GetConnection(connectionId);

        if (!connection.TryGetLocatorAsUri(out Uri? openAIUri) || openAIUri is null)
        {
            throw new InvalidOperationException("Failed to get Azure OpenAI connection URI from AI Project.");
        }

        // Create Azure OpenAI client using the connection
        var azureOpenAIClient = new AzureOpenAIClient(
            new Uri($"https://{openAIUri.Host}"),
            credential,
            CreateAzureOpenAIClientOptions(config));
        var chatClient = azureOpenAIClient.GetChatClient(modelName);

        // Convert to IChatClient using Microsoft.Extensions.AI
        return chatClient.AsIChatClient();
    }

    private static IChatClient CreateAzureOpenAIChatClient(
        Uri endpoint,
        string modelName,
        TokenCredential credential,
        AzureAIProviderConfig? config)
    {
        // Direct Azure OpenAI endpoint with OAuth
        var azureOpenAIClient = new AzureOpenAIClient(endpoint, credential, CreateAzureOpenAIClientOptions(config));
        var chatClient = azureOpenAIClient.GetChatClient(modelName);

        // Convert to IChatClient using Microsoft.Extensions.AI
        return chatClient.AsIChatClient();
    }

    private static IChatClient CreateAzureOpenAIChatClientWithKey(
        Uri endpoint,
        string modelName,
        string apiKey,
        AzureAIProviderConfig? config)
    {
        // Direct Azure OpenAI endpoint with API key
        var azureOpenAIClient = new AzureOpenAIClient(
            endpoint,
            new System.ClientModel.ApiKeyCredential(apiKey),
            CreateAzureOpenAIClientOptions(config));
        var chatClient = azureOpenAIClient.GetChatClient(modelName);

        // Convert to IChatClient using Microsoft.Extensions.AI
        return chatClient.AsIChatClient();
    }

    private static AIProjectClientOptions CreateProjectClientOptions(AzureAIProviderConfig? config)
    {
        var options = config?.ProjectServiceVersion is { } serviceVersion
            ? new AIProjectClientOptions(ToSdkProjectServiceVersion(serviceVersion))
            : new AIProjectClientOptions();

        if (config is null)
            return options;

        if (!string.IsNullOrEmpty(config.UserAgentApplicationId))
            options.UserAgentApplicationId = config.UserAgentApplicationId;

        ApplyPipelineOptions(options, config.NetworkTimeoutMs, config.EnableDistributedTracing);

        return options;
    }

    private static AzureOpenAIClientOptions CreateAzureOpenAIClientOptions(AzureAIProviderConfig? config)
    {
        var options = config?.OpenAIServiceVersion is { } serviceVersion
            ? new AzureOpenAIClientOptions(ToSdkOpenAIServiceVersion(serviceVersion))
            : new AzureOpenAIClientOptions();

        if (config is null)
            return options;

        if (!string.IsNullOrEmpty(config.OpenAIAudience))
            options.Audience = new AzureOpenAIAudience(config.OpenAIAudience);

        if (config.OpenAIDefaultHeaders is { Count: > 0 })
            options.DefaultHeaders = config.OpenAIDefaultHeaders;

        if (config.OpenAIDefaultQueryParameters is { Count: > 0 })
            options.DefaultQueryParameters = config.OpenAIDefaultQueryParameters;

        if (!string.IsNullOrEmpty(config.UserAgentApplicationId))
            options.UserAgentApplicationId = config.UserAgentApplicationId;

        ApplyPipelineOptions(options, config.NetworkTimeoutMs, config.EnableDistributedTracing);

        return options;
    }

    private static AIProjectClientOptions.ServiceVersion ToSdkProjectServiceVersion(AzureAIProjectServiceVersion version)
        => version switch
        {
            AzureAIProjectServiceVersion.V2025_05_01 => AIProjectClientOptions.ServiceVersion.V2025_05_01,
            AzureAIProjectServiceVersion.V1 => AIProjectClientOptions.ServiceVersion.V1,
            _ => throw new ArgumentOutOfRangeException(nameof(version), version, "Unsupported Azure AI Projects service version.")
        };

    private static AzureOpenAIClientOptions.ServiceVersion ToSdkOpenAIServiceVersion(AzureAIOpenAIServiceVersion version)
        => version switch
        {
            AzureAIOpenAIServiceVersion.V2024_06_01 => AzureOpenAIClientOptions.ServiceVersion.V2024_06_01,
            AzureAIOpenAIServiceVersion.V2024_08_01_Preview => AzureOpenAIClientOptions.ServiceVersion.V2024_08_01_Preview,
            AzureAIOpenAIServiceVersion.V2024_09_01_Preview => AzureOpenAIClientOptions.ServiceVersion.V2024_09_01_Preview,
            AzureAIOpenAIServiceVersion.V2024_10_01_Preview => AzureOpenAIClientOptions.ServiceVersion.V2024_10_01_Preview,
            AzureAIOpenAIServiceVersion.V2024_10_21 => AzureOpenAIClientOptions.ServiceVersion.V2024_10_21,
            AzureAIOpenAIServiceVersion.V2024_12_01_Preview => AzureOpenAIClientOptions.ServiceVersion.V2024_12_01_Preview,
            AzureAIOpenAIServiceVersion.V2025_01_01_Preview => AzureOpenAIClientOptions.ServiceVersion.V2025_01_01_Preview,
            AzureAIOpenAIServiceVersion.V2025_03_01_Preview => AzureOpenAIClientOptions.ServiceVersion.V2025_03_01_Preview,
            AzureAIOpenAIServiceVersion.V2025_04_01_Preview => AzureOpenAIClientOptions.ServiceVersion.V2025_04_01_Preview,
            _ => throw new ArgumentOutOfRangeException(nameof(version), version, "Unsupported Azure OpenAI service version.")
        };

    private static void ApplyPipelineOptions(
        ClientPipelineOptions options,
        int? networkTimeoutMs,
        bool? enableDistributedTracing)
    {
        if (networkTimeoutMs.HasValue)
            options.NetworkTimeout = TimeSpan.FromMilliseconds(networkTimeoutMs.Value);

        if (enableDistributedTracing.HasValue)
            options.EnableDistributedTracing = enableDistributedTracing.Value;
    }

    public IProviderErrorHandler CreateErrorHandler()
    {
        return new AzureAIErrorHandler();
    }

    public ProviderMetadata GetMetadata()
    {
        return new ProviderMetadata
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            DocumentationUri = new Uri("https://learn.microsoft.com/en-us/azure/ai-studio/"),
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
                }
            }
        };
    }

    public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
    {
        var errors = new List<ProviderValidationIssue>();

        if (string.IsNullOrEmpty(config.ModelName))
            errors.Add(new ProviderValidationIssue("provider.model_required", "modelName", "Model name (deployment name) is required for Azure AI"));

        var azureConfig = config.ProviderConfiguration.CanonicalPayload.IsEmpty ? null :
            JsonSerializer.Deserialize(config.ProviderConfiguration.CanonicalPayload.AsSpan(), AzureAIJsonContext.Default.AzureAIProviderConfig);
        if (azureConfig is not null)
        {
            if (azureConfig.ProjectServiceVersion.HasValue && !Enum.IsDefined(azureConfig.ProjectServiceVersion.Value))
                errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig", "Azure AI ProjectServiceVersion must be a supported AIProjectClientOptions.ServiceVersion value."));

            if (azureConfig.OpenAIServiceVersion.HasValue && !Enum.IsDefined(azureConfig.OpenAIServiceVersion.Value))
                errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig", "Azure AI OpenAIServiceVersion must be a supported AzureOpenAIClientOptions.ServiceVersion value."));

            if (azureConfig.NetworkTimeoutMs is <= 0)
                errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig", "Azure AI NetworkTimeoutMs must be greater than 0 when specified."));
        }

        return errors.Count > 0
            ? ProviderValidationResult.Failure(errors.ToArray())
            : ProviderValidationResult.Success();
    }
}
