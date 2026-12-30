using System;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HPD.Agent;
using HPD.Agent.Providers;
using HPD.Agent.ErrorHandling;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.HuggingFace;

/// <summary>
/// HuggingFace Serverless Inference API provider implementation.
/// Supports text generation models hosted on HuggingFace's Inference API.
/// </summary>
/// <remarks>
/// <para>
/// This provider uses the HuggingFace Serverless Inference API which provides:
/// - Free access to thousands of models
/// - Automatic model loading and caching
/// - Rate limiting based on your account tier
/// - Support for various model architectures (LLMs, code models, etc.)
/// </para>
/// <para>
/// Supported model types:
/// - Text generation models (GPT, LLaMA, Mistral, etc.)
/// - Instruction-tuned models (chat/instruct variants)
/// - Code generation models (StarCoder, CodeLLaMA, etc.)
/// </para>
/// <para>
/// Authentication:
/// - Requires a HuggingFace API token
/// - Get your token from: https://huggingface.co/settings/tokens
/// </para>
/// </remarks>
[HpdProvider("huggingface", "Hugging Face")]
[HpdProviderBackend("platform", ProviderAuthenticationKind.ApiKey, IsDefaultBackend = true, IsDefaultAuthentication = true, DefaultSecretKey = "huggingface:ApiKey")]
[HpdProviderBackend("platform", ProviderAuthenticationKind.OAuth, IsInteractive = true, SupportsRefresh = true)]
[HpdProviderFamily(ProviderClientFamily.Chat)]
[HpdProviderFamily(ProviderClientFamily.ModelCatalog, BindsModelToClient = false)]
[HpdProviderPayload(ProviderClientFamily.Chat, ProviderPayloadKind.Configuration, typeof(HuggingFaceProviderConfig), typeof(HuggingFaceJsonContext))]
[HpdProviderPayload(ProviderClientFamily.Chat, ProviderPayloadKind.OperationOptions, typeof(HuggingFaceChatRequestOptions), typeof(HuggingFaceJsonContext))]
[HpdProviderPayload(ProviderClientFamily.ModelCatalog, ProviderPayloadKind.Configuration, typeof(HuggingFaceProviderConfig), typeof(HuggingFaceJsonContext))]
[HpdProviderSecretAlias("huggingface:ApiKey", "HUGGINGFACE_API_KEY")]
internal class HuggingFaceProvider : IProvider, IProviderClientFactory<IChatClient>, IProviderClientFactory<IModelCatalogClient>, IProviderSecretAliasProvider
{
    private static readonly Uri DefaultEndpoint = new("https://router.huggingface.co/");

    public string ProviderKey => "huggingface";
    public string DisplayName => "Hugging Face";

    /// <summary>
    /// Runtime secret aliases (parallel to the <c>[HpdProviderSecretAlias]</c> manifest attribute)
    /// so that explicitly-registered providers can resolve secrets without a generated composition.
    /// </summary>
    public IReadOnlyList<ProviderSecretAliasRegistration> SecretAliases { get; } =
        new ProviderSecretAliasRegistration[]
        {
            new("huggingface:ApiKey", new[] { "HUGGINGFACE_API_KEY" }),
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
        var apiKey = context.CredentialBinding is ProviderCredentialBindingContext.ConstructionTime construction
            ? construction.Lease.Credential switch
            {
                ProviderCredential.ApiKey value => value.Value.Value.ToString(),
                ProviderCredential.BearerToken value => value.Value.Value.ToString(),
                _ => throw new InvalidOperationException("Hugging Face requires API-key or OAuth bearer authentication.")
            }
            : throw new InvalidOperationException("Hugging Face captures its credential during construction.");

        string? modelName = config.ModelName;
        if (string.IsNullOrEmpty(modelName))
        {
            throw new InvalidOperationException("For HuggingFace, the ModelName (repository ID) must be configured.");
        }

        var endpoint = config.Endpoint ?? DefaultEndpoint;

        var client = new global::HuggingFace.HuggingFaceInferenceClient(apiKey, baseUri: endpoint);
        IChatClient configured = new ReasoningHistoryChatClient(new HuggingFaceConfiguredChatClient(client, modelName), keepSigned: false);
        return ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
        {
            Client = configured,
            Owner = ProviderClientConstructionUtilities.Own(configured)
        });
    }

    /// <summary>The Inference Providers model catalog, read from <c>v1/models</c> on the router.</summary>
    ValueTask<ProviderClientConstruction<IModelCatalogClient>> IProviderClientFactory<IModelCatalogClient>.CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var config = context.EffectiveConfig;
        // The list itself is public, but the catalog uses the same API-key or OAuth bearer credential as chat, which every
        // Hugging Face setup has, so one credential path serves both.
        var apiKey = context.CredentialBinding is ProviderCredentialBindingContext.ConstructionTime construction
            ? construction.Lease.Credential switch
            {
                ProviderCredential.ApiKey value => value.Value.Value.ToString(),
                ProviderCredential.BearerToken value => value.Value.Value.ToString(),
                _ => throw new InvalidOperationException("Hugging Face requires API-key or OAuth bearer authentication.")
            }
            : throw new InvalidOperationException("Hugging Face captures its credential during construction.");
        var httpClient = context.Services.HttpClientFactory.CreateClient("hpd-provider-huggingface-models");
        httpClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {apiKey}");
        foreach (var header in config.CustomHeaders)
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        var endpoint = config.Endpoint ?? DefaultEndpoint;
        // The chat endpoint may name the router's /v1 path; the catalog adds it itself.
        var path = endpoint.AbsoluteUri.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/v1".Length];
        endpoint = new Uri(path + "/");
        return ValueTask.FromResult(new ProviderClientConstruction<IModelCatalogClient>
        {
            Client = new HuggingFaceModelCatalogClient(
                httpClient, endpoint, config.Provider.Backend.BackendKey, context.Services.TimeProvider),
            Owner = ProviderClientConstructionUtilities.Own(httpClient)
        });
    }

    public IProviderErrorHandler CreateErrorHandler()
    {
        return new HuggingFaceErrorHandler();
    }

    public ProviderMetadata GetMetadata()
    {
        return new ProviderMetadata
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            DocumentationUri = new Uri("https://huggingface.co/docs/api-inference/index"),
            Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
            {
                [ProviderClientFamily.Chat] = new()
                {
                    Family = ProviderClientFamily.Chat,
                    Capabilities = new Dictionary<string, object?>
                    {
                        ["SupportsStreaming"] = true,
                        ["SupportsFunctionCalling"] = false,
                        ["SupportsVision"] = false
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

    [UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code", Justification = "Provider properly registers AOT-compatible deserializer in provider module")]
    public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
    {
        var errors = new List<ProviderValidationIssue>();

        if (config.Family != ProviderClientFamily.Chat && config.Family != ProviderClientFamily.ModelCatalog)
            errors.Add(new ProviderValidationIssue("provider.family_unsupported", "family", "Hugging Face supports only chat and the model catalog."));

        if (config.Family != ProviderClientFamily.ModelCatalog && string.IsNullOrEmpty(config.ModelName))
            errors.Add(new ProviderValidationIssue("provider.model_required", "modelName", "Model name (repository ID like 'meta-llama/Meta-Llama-3-8B-Instruct') is required"));

        return errors.Count > 0
            ? ProviderValidationResult.Failure(errors.ToArray())
            : ProviderValidationResult.Success();
    }

    /// <summary>
    /// Wrapper chat client that applies HuggingFace configuration options to requests.
    /// </summary>
    internal sealed class HuggingFaceConfiguredChatClient : IChatClient
    {
        private readonly global::HuggingFace.HuggingFaceInferenceClient _client;
        private readonly string _modelName;
        private ChatClientMetadata? _metadata;

        public HuggingFaceConfiguredChatClient(
            global::HuggingFace.HuggingFaceInferenceClient client,
            string modelName)
        {
            _client = client;
            _modelName = modelName;
        }

        public void Dispose()
        {
            // Dispose the underlying client
            _client?.Dispose();
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            return
                serviceKey is not null ? null :
                serviceType == typeof(ChatClientMetadata) ? (_metadata ??= new("huggingface", _client.BaseUri, _modelName)) :
                serviceType == typeof(ProviderStreamingUsageSemanticsDeclaration) ? StreamingUsage :
                serviceType?.IsInstanceOfType(_client) is true ? _client :
                null;
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var effectiveOptions = options?.Clone() ?? new ChatOptions();
            if (string.IsNullOrWhiteSpace(effectiveOptions.ModelId))
                effectiveOptions.ModelId = _modelName;

            var request = HuggingFaceChatRequestOptionKeys.BuildRequest(messages, effectiveOptions, _modelName, stream: false);
            var response = await _client.ChatCompletionsAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
            return ToChatResponse(response);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var effectiveOptions = options?.Clone() ?? new ChatOptions();
            if (string.IsNullOrWhiteSpace(effectiveOptions.ModelId))
                effectiveOptions.ModelId = _modelName;

            var request = HuggingFaceChatRequestOptionKeys.BuildRequest(messages, effectiveOptions, _modelName, stream: true);
            await foreach (var update in ProjectStreamAsync(
                _client.ChatCompletionsAsStreamAsync(request, cancellationToken: cancellationToken), cancellationToken).ConfigureAwait(false))
            {
                yield return update;
            }
        }

        /// <summary>Projects the router's chunks, reporting usage once after the stream.</summary>
        internal static async IAsyncEnumerable<ChatResponseUpdate> ProjectStreamAsync(
            IAsyncEnumerable<global::HuggingFace.ChatCompletionChunk> chunks,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            global::HuggingFace.ChatCompletionChunk? lastUsageChunk = null;
            await foreach (var chunk in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (chunk.Usage is not null)
                    lastUsageChunk = chunk;
                yield return ToChatResponseUpdate(chunk);
            }

            // The router's usage object holds the request's totals; whichever chunks carry it, report the latest
            // once, after the stream, so the FinalOnly declaration holds.
            if (lastUsageChunk?.Usage is { } usage)
            {
                var usageUpdate = new ChatResponseUpdate
                {
                    RawRepresentation = lastUsageChunk,
                    ResponseId = lastUsageChunk.Id,
                    ModelId = lastUsageChunk.Model,
                    Role = ChatRole.Assistant
                };
                usageUpdate.Contents.Add(ToUsageContent(usage));
                yield return usageUpdate;
            }
        }

        /// <summary>The streaming usage contract of this client: at most one usage update, after the stream.</summary>
        internal static readonly ProviderStreamingUsageSemanticsDeclaration StreamingUsage = new(
            ProviderClientFamily.Chat,
            UsageUpdateSemantics.FinalOnly,
            "huggingface/HPD.HuggingFaceConfiguredChatClient+HuggingFace@0.4.2",
            "huggingface-terminal-usage");

        private static ChatResponse ToChatResponse(global::HuggingFace.ChatCompletion response)
        {
            var choice = response.Choices.Count > 0 ? response.Choices[0] : null;
            var message = new ChatMessage
            {
                Role = ChatRole.Assistant,
                RawRepresentation = response
            };

            if (choice?.Message.IsText is true && choice.Message.Text is { } text)
            {
                message.Contents.Add(new TextContent(text.Content) { RawRepresentation = text });
            }
            else if (choice?.Message.IsToolCall is true && choice.Message.ToolCall is { } toolCall)
            {
                foreach (var call in toolCall.ToolCalls)
                {
                    message.Contents.Add(new FunctionCallContent(
                        call.Id,
                        call.Function.Name,
                        ParseArguments(call.Function.Arguments))
                    {
                        RawRepresentation = call
                    });
                }
            }

            var chatResponse = new ChatResponse(message)
            {
                RawRepresentation = response,
                ResponseId = response.Id,
                ModelId = response.Model,
                FinishReason = ToFinishReason(choice?.FinishReason)
            };

            chatResponse.Usage = new UsageDetails
            {
                InputTokenCount = response.Usage.PromptTokens,
                OutputTokenCount = response.Usage.CompletionTokens,
                TotalTokenCount = response.Usage.TotalTokens
            };

            return chatResponse;
        }

        private static ChatResponseUpdate ToChatResponseUpdate(global::HuggingFace.ChatCompletionChunk chunk)
        {
            var choice = chunk.Choices.Count > 0 ? chunk.Choices[0] : null;
            var update = new ChatResponseUpdate
            {
                RawRepresentation = chunk,
                ResponseId = chunk.Id,
                ModelId = chunk.Model,
                Role = ChatRole.Assistant,
                FinishReason = ToFinishReason(choice?.FinishReason)
            };

            if (choice?.Delta.IsTextMessage is true && choice.Delta.TextMessage is { } text)
            {
                update.Contents.Add(new TextContent(text.Content) { RawRepresentation = text });
            }
            else if (choice?.Delta.IsToolCall is true && choice.Delta.ToolCall is { } toolCall)
            {
                foreach (var call in toolCall.ToolCalls)
                {
                    update.Contents.Add(new FunctionCallContent(
                        call.Id,
                        call.Function.Name ?? string.Empty,
                        ParseArguments(call.Function.Arguments))
                    {
                        RawRepresentation = call
                    });
                }
            }

            return update;
        }

        internal static UsageContent ToUsageContent(global::HuggingFace.Usage usage) => new(new UsageDetails
        {
            InputTokenCount = usage.PromptTokens,
            OutputTokenCount = usage.CompletionTokens,
            TotalTokenCount = usage.TotalTokens
        });

        private static ChatFinishReason? ToFinishReason(string? finishReason)
            => finishReason switch
            {
                null => null,
                "stop" => ChatFinishReason.Stop,
                "length" => ChatFinishReason.Length,
                "tool_calls" => ChatFinishReason.ToolCalls,
                _ => new ChatFinishReason(finishReason)
            };

        private static IDictionary<string, object?>? ParseArguments(object? arguments)
        {
            if (arguments is null)
                return null;

            if (arguments is IDictionary<string, object?> dictionary)
                return dictionary;

            if (arguments is JsonElement element)
                return ParseArguments(element);

            if (arguments is string json)
            {
                try
                {
                    using var document = JsonDocument.Parse(json);
                    return ParseArguments(document.RootElement);
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            return null;
        }

        private static IDictionary<string, object?>? ParseArguments(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object)
                return null;

            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                result[property.Name] = property.Value.Clone();
            }

            return result;
        }
    }
}
