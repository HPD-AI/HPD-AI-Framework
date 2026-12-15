using System;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Text.Json;
using OllamaSharp;
using HPD.Agent;
using HPD.Agent.Providers;
using HPD.Agent.ErrorHandling;
using Microsoft.Extensions.AI;

#pragma warning disable MEAI001 // Decision clients are an experimental Microsoft.Extensions.AI contract.

namespace HPD.Agent.Providers.Ollama;

/// <summary>
/// Ollama provider implementation for local and remote Ollama instances.
/// </summary>
/// <remarks>
/// <para>
/// This provider uses the OllamaSharp library to communicate with Ollama servers.
/// Supports all Ollama models and configuration options.
/// </para>
/// <para>
/// Endpoint formats:
/// - Local: http://localhost:11434 (default)
/// - Remote: http://your-server:11434
/// </para>
/// <para>
/// Provider-specific acquisition settings are stored in <c>Clients.Chat.ProviderConfig</c>
/// and validated as <see cref="OllamaProviderConfig"/> through generated composition.
/// </para>
/// </remarks>
[HpdProvider("ollama", "Ollama", DocumentationUrl = "https://ollama.com/")]
[HpdProviderBackend("local", ProviderAuthenticationKind.Anonymous, IsDefaultBackend = true, IsDefaultAuthentication = true)]
[HpdProviderFamily(ProviderClientFamily.Chat)]
[HpdProviderFamily(ProviderClientFamily.Decision)]
[HpdProviderFamily(ProviderClientFamily.ModelCatalog, BindsModelToClient = false)]
[HpdProviderPayload(ProviderClientFamily.Chat, ProviderPayloadKind.Configuration, typeof(OllamaProviderConfig), typeof(OllamaJsonContext))]
[HpdProviderPayload(ProviderClientFamily.Decision, ProviderPayloadKind.Configuration, typeof(OllamaProviderConfig), typeof(OllamaJsonContext))]
[HpdProviderPayload(ProviderClientFamily.ModelCatalog, ProviderPayloadKind.Configuration, typeof(OllamaProviderConfig), typeof(OllamaJsonContext))]
[HpdProviderPayload(ProviderClientFamily.Chat, ProviderPayloadKind.OperationOptions, typeof(OllamaChatRequestOptions), typeof(OllamaJsonContext))]
[HpdProviderSecretAlias("ollama:Endpoint", "OLLAMA_ENDPOINT")]
[HpdProviderSecretAlias("ollama:Host", "OLLAMA_HOST")]
internal class OllamaProvider :
    IProvider,
    IProviderClientFactory<IChatClient>,
    IProviderClientFactory<IDecisionClient>,
    IProviderClientFactory<IModelCatalogClient>,
    IProviderSecretAliasProvider
{
    internal static readonly Uri DefaultEndpoint = new("http://localhost:11434");

    /// <summary>Ollama's System One limits: 64 questions, 255 choice options and 10 score levels.</summary>
    internal static readonly DecisionRequestLimits DecisionLimits = new(MaxQuestions: 64, MaxChoiceCandidates: 255, MaxScoreLevels: 10);

    public string ProviderKey => "ollama";
    public string DisplayName => "Ollama";

    /// <summary>
    /// Runtime secret aliases (parallel to the <c>[HpdProviderSecretAlias]</c> manifest attribute)
    /// so that explicitly-registered providers can resolve secrets without a generated composition.
    /// </summary>
    public IReadOnlyList<ProviderSecretAliasRegistration> SecretAliases { get; } =
        new ProviderSecretAliasRegistration[]
        {
            new("ollama:Endpoint", new[] { "OLLAMA_ENDPOINT" }),
            new("ollama:Host", new[] { "OLLAMA_HOST" }),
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
        ProviderClientConstructionUtilities.RequireAnonymous(context.CredentialBinding);
        var config = context.EffectiveConfig;
        var endpoint = config.Endpoint ?? DefaultEndpoint;

        if (string.IsNullOrEmpty(config.ModelName))
        {
            throw new InvalidOperationException("Model name is required for Ollama provider.");
        }

        var providerConfig = ReadConfig(config);

        var httpClient = context.Services.HttpClientFactory.CreateClient("hpd-provider-ollama");
        httpClient.BaseAddress = endpoint;
        if (providerConfig?.TimeoutMs is { } timeoutMs)
        {
            httpClient.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
        }

        var client = new OllamaApiClient(httpClient, config.ModelName);

        if (config.CustomHeaders.Count > 0)
        {
            foreach (var header in config.CustomHeaders)
            {
                client.DefaultRequestHeaders[header.Key] = header.Value;
            }
        }

        IChatClient configured = CreateChatClient(client, config.ModelName, endpoint, providerConfig);
        return ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
        {
            Client = configured,
            Owner = ProviderClientConstructionUtilities.Own(httpClient, configured)
        });
    }

    /// <summary>
    /// A decision client for the decision models Ollama serves over the System One protocol,
    /// at <c>{endpoint}/v1/systemone</c>.
    /// </summary>
    ValueTask<ProviderClientConstruction<IDecisionClient>> IProviderClientFactory<IDecisionClient>.CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        ProviderClientConstructionUtilities.RequireAnonymous(context.CredentialBinding);
        var config = context.EffectiveConfig;
        if (string.IsNullOrEmpty(config.ModelName))
            throw new InvalidOperationException("Model name is required for Ollama decisions.");

        var providerConfig = ReadConfig(config);
        var httpClient = context.Services.HttpClientFactory.CreateClient("hpd-provider-ollama-decisions");
        if (providerConfig?.TimeoutMs is { } timeoutMs)
            httpClient.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
        foreach (var header in config.CustomHeaders)
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);

        IDecisionClient client = new SystemOneDecisionClient(
            httpClient, config.Endpoint ?? DefaultEndpoint, ProviderKey, config.ModelName, DecisionLimits, SystemOneMedia.Images);
        return ValueTask.FromResult(new ProviderClientConstruction<IDecisionClient>
        {
            Client = client,
            Owner = ProviderClientConstructionUtilities.Own(httpClient, client)
        });
    }

    /// <summary>The server's own model catalog: the models it has pulled and the context it runs them with.</summary>
    ValueTask<ProviderClientConstruction<IModelCatalogClient>> IProviderClientFactory<IModelCatalogClient>.CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        ProviderClientConstructionUtilities.RequireAnonymous(context.CredentialBinding);
        var config = context.EffectiveConfig;
        var endpoint = config.Endpoint ?? DefaultEndpoint;
        if (!endpoint.AbsoluteUri.EndsWith('/'))
            endpoint = new Uri(endpoint.AbsoluteUri + "/");
        var httpClient = context.Services.HttpClientFactory.CreateClient("hpd-provider-ollama-models");
        if (ReadConfig(config)?.TimeoutMs is { } timeoutMs)
            httpClient.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
        foreach (var header in config.CustomHeaders)
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        return ValueTask.FromResult(new ProviderClientConstruction<IModelCatalogClient>
        {
            Client = new OllamaModelCatalogClient(
                httpClient, endpoint, config.Provider.Backend.BackendKey, context.Services.TimeProvider),
            Owner = ProviderClientConstructionUtilities.Own(httpClient)
        });
    }

    /// <summary>Builds the chat client stack that the chat factory returns.</summary>
    internal static IChatClient CreateChatClient(
        OllamaApiClient client, string modelName, Uri endpoint, OllamaProviderConfig? providerConfig) =>
        new OllamaConfiguredChatClient(client, modelName, endpoint, providerConfig)
            .WithStreamingUsageSemantics(StreamingUsage);

    /// <summary>
    /// OllamaSharp 5.5.0's <c>AbstractionMapper.ToChatResponseUpdate</c> adds a <c>UsageContent</c> only for the
    /// <c>ChatDoneResponseStream</c> (<c>"done": true</c>), the last line of an Ollama chat stream.
    /// </summary>
    internal static readonly ProviderStreamingUsageSemanticsDeclaration StreamingUsage = new(
        ProviderClientFamily.Chat,
        UsageUpdateSemantics.FinalOnly,
        "ollama/OllamaSharp@5.5.0/OllamaApiClient",
        "ollama-done-chunk-usage");

    public IProviderErrorHandler CreateErrorHandler()
    {
        return new OllamaErrorHandler();
    }

    public ProviderMetadata GetMetadata()
    {
        return new ProviderMetadata
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            DocumentationUri = new Uri("https://ollama.com/"),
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

        if (config.Family is not (ProviderClientFamily.Chat or ProviderClientFamily.Decision or ProviderClientFamily.ModelCatalog))
            errors.Add(new ProviderValidationIssue("provider.family_unsupported", "family", "Ollama supports chat, decisions and its model catalog."));

        if (config.Family != ProviderClientFamily.ModelCatalog && string.IsNullOrEmpty(config.ModelName))
            errors.Add(new ProviderValidationIssue("provider.model_required", "modelName", "Model name is required for Ollama"));

        var providerConfig = ReadConfig(config);
        if (providerConfig?.TimeoutMs is <= 0)
            errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig", "TimeoutMs must be greater than zero when specified."));

        return errors.Count > 0
            ? ProviderValidationResult.Failure(errors.ToArray())
            : ProviderValidationResult.Success();
    }

    private static OllamaProviderConfig? ReadConfig(EffectiveProviderClientConfig config) =>
        config.ProviderConfiguration.CanonicalPayload.IsEmpty
            ? null
            : JsonSerializer.Deserialize(
                config.ProviderConfiguration.CanonicalPayload.AsSpan(),
                OllamaJsonContext.Default.OllamaProviderConfig);
}
