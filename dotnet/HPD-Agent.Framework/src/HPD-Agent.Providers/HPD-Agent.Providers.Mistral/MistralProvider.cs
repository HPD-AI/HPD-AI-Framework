using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Mistral;

/// <summary>
/// Mistral provider implementation using the generated Mistral SDK and Microsoft.Extensions.AI.
/// </summary>
[HpdProvider("mistral", "Mistral")]
[HpdProviderBackend("platform", ProviderAuthenticationKind.ApiKey, IsDefaultBackend = true, IsDefaultAuthentication = true, DefaultSecretKey = "mistral:ApiKey")]
[HpdProviderFamily(ProviderClientFamily.Chat)]
[HpdProviderFamily(ProviderClientFamily.ModelCatalog, BindsModelToClient = false)]
[HpdProviderPayload(ProviderClientFamily.Chat, ProviderPayloadKind.Configuration, typeof(MistralProviderConfig), typeof(MistralJsonContext))]
[HpdProviderPayload(ProviderClientFamily.Chat, ProviderPayloadKind.OperationOptions, typeof(MistralChatRequestOptions), typeof(MistralJsonContext))]
[HpdProviderPayload(ProviderClientFamily.ModelCatalog, ProviderPayloadKind.Configuration, typeof(MistralProviderConfig), typeof(MistralJsonContext))]
[HpdProviderSecretAlias("mistral:ApiKey", "MISTRAL_API_KEY")]
internal class MistralProvider :
    IProvider,
    IProviderClientFactory<IChatClient>,
    IProviderClientFactory<IModelCatalogClient>,
    IProviderSecretAliasProvider
{
    public string ProviderKey => "mistral";
    public string DisplayName => "Mistral";

    /// <summary>
    /// Runtime secret aliases (parallel to the <c>[HpdProviderSecretAlias]</c> manifest attribute)
    /// so that explicitly-registered providers can resolve secrets without a generated composition.
    /// </summary>
    public IReadOnlyList<ProviderSecretAliasRegistration> SecretAliases { get; } =
        new ProviderSecretAliasRegistration[]
        {
            new("mistral:ApiKey", new[] { "MISTRAL_API_KEY" }),
        };

    [UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code", Justification = "Provider registers AOT-compatible deserializer in provider module")]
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

        string? modelName = config.ModelName;
        if (string.IsNullOrWhiteSpace(modelName))
            throw new InvalidOperationException("For Mistral, the ModelName must be configured.");

        var client = CreateMistralClient(apiKey);

        IChatClient configured = CreateChatClient(client, modelName);
        return ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
        {
            Client = configured,
            Owner = ProviderClientConstructionUtilities.Own(configured)
        });
    }

    /// <summary>Mistral's own model catalog, read from <c>/v1/models</c>.</summary>
    ValueTask<ProviderClientConstruction<IModelCatalogClient>> IProviderClientFactory<IModelCatalogClient>.CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var config = context.EffectiveConfig;
        var apiKey = ProviderClientConstructionUtilities.GetRequiredApiKey(context.CredentialBinding);
        var httpClient = context.Services.HttpClientFactory.CreateClient("hpd-provider-mistral-models");
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"Bearer {apiKey}");
        foreach (var header in config.CustomHeaders)
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        return ValueTask.FromResult(new ProviderClientConstruction<IModelCatalogClient>
        {
            Client = new MistralModelCatalogClient(
                httpClient,
                config.Endpoint ?? new Uri("https://api.mistral.ai"),
                config.Provider.Backend.BackendKey,
                context.Services.TimeProvider),
            Owner = ProviderClientConstructionUtilities.Own(httpClient)
        });
    }

    public IProviderErrorHandler CreateErrorHandler()
    {
        return new MistralErrorHandler();
    }

    public ProviderMetadata GetMetadata()
    {
        return new ProviderMetadata
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            DocumentationUri = new Uri("https://docs.mistral.ai/"),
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
                        ["SupportsAudioInput"] = true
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

    [UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code", Justification = "Provider registers AOT-compatible deserializer in provider module")]
    public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
    {
        var errors = new List<ProviderValidationIssue>();

        if (config.Family is not (ProviderClientFamily.Chat or ProviderClientFamily.ModelCatalog))
            errors.Add(new ProviderValidationIssue("provider.family_unsupported", "family", "Mistral supports only chat and its model catalog."));

        if (config.Family != ProviderClientFamily.ModelCatalog && string.IsNullOrWhiteSpace(config.ModelName))
            errors.Add(new ProviderValidationIssue("provider.model_required", "modelName", "Model name is required for Mistral"));

        return errors.Count > 0
            ? ProviderValidationResult.Failure(errors.ToArray())
            : ProviderValidationResult.Success();
    }

    /// <summary>Creates the SDK client with the API key as its bearer authorization.</summary>
    /// <remarks>
    /// The SDK's bearer constructor registers the <c>Http</c>/<c>Bearer</c> authorization its operations require.
    /// A hand-built <c>ApiKey</c>-typed authorization does not satisfy that requirement, and every request fails.
    /// </remarks>
    internal static global::Mistral.MistralClient CreateMistralClient(
        string apiKey, System.Net.Http.HttpClient? httpClient = null, Uri? baseUri = null) =>
        new(apiKey, httpClient, baseUri);

    /// <summary>Builds the chat client stack that <see cref="CreateAsync"/> returns.</summary>
    internal static IChatClient CreateChatClient(global::Mistral.MistralClient client, string modelName) =>
        new ReasoningHistoryChatClient(new MistralConfiguredChatClient(new CacheKeyClient(client), modelName), keepSigned: false).WithStreamingUsageSemantics(StreamingUsage);

    /// <summary>
    /// The Mistral 1.0.0 SDK's <c>IChatClient.GetStreamingResponseAsync</c> adds a <c>UsageContent</c> to every chunk
    /// whose <c>usage</c> is set. Mistral's usage object holds the request's totals (it is sent on the last chunk), so
    /// a later value replaces an earlier one.
    /// </summary>
    internal static readonly ProviderStreamingUsageSemanticsDeclaration StreamingUsage = new(
        ProviderClientFamily.Chat,
        UsageUpdateSemantics.CumulativeSnapshot,
        "mistral/Mistral@1.0.0/MistralClient",
        "mistral-usage-chunk");

    // Innermost, so a key in the developer's request options is already on the request.
    private sealed class CacheKeyClient(IChatClient innerClient) : PromptCacheKeyChatClient(innerClient)
    {
        protected override object Apply(object? request, ChatOptions options, string key)
        {
            var completion = request as global::Mistral.ChatCompletionRequest
                ?? new global::Mistral.ChatCompletionRequest { Model = options.ModelId ?? string.Empty, Messages = [] };
            completion.PromptCacheKey ??= key;
            return completion;
        }
    }

    private sealed class MistralConfiguredChatClient : IChatClient
    {
        private readonly IChatClient _innerClient;
        private readonly string _modelName;
        private ChatClientMetadata? _metadata;

        public MistralConfiguredChatClient(IChatClient innerClient, string modelName)
        {
            _innerClient = innerClient ?? throw new ArgumentNullException(nameof(innerClient));
            _modelName = modelName ?? throw new ArgumentNullException(nameof(modelName));
        }

        public ChatClientMetadata Metadata =>
            _metadata ??= new ChatClientMetadata("mistral", defaultModelId: _modelName);

        public void Dispose() => _innerClient.Dispose();

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            if (serviceType == typeof(ChatClientMetadata))
                return Metadata;

            return _innerClient.GetService(serviceType, serviceKey);
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => _innerClient.GetResponseAsync(messages, PrepareOptions(options), cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => _innerClient.GetStreamingResponseAsync(messages, PrepareOptions(options), cancellationToken);

        private ChatOptions PrepareOptions(ChatOptions? options)
        {
            var merged = options?.Clone() ?? new ChatOptions();
            if (string.IsNullOrWhiteSpace(merged.ModelId))
                merged.ModelId = _modelName;

            MistralChatRequestOptionKeys.ApplyRawRequestOptions(merged);

            return merged;
        }
    }
}
