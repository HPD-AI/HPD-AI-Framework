using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace HPD.Agent.Providers.OpenAI;

/// <summary>
/// The Codex models the signed-in ChatGPT account may use, as the Codex models endpoint lists them.
/// </summary>
/// <remarks>
/// <para>
/// The list belongs to the account, so the client signs each request with the backend's own request-time
/// credential, as the chat client does. It reads the context window, the reasoning levels and the default level,
/// and the input modalities. Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source
/// <c>openai-codex</c>.
/// </para>
/// <para>The endpoint is not an official OpenAI developer contract. It may change without notice.</para>
/// </remarks>
internal sealed class OpenAICodexModelCatalogClient(HttpClient http, Uri modelsEndpoint, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "openai-codex";

    // The endpoint leaves out models newer than the client version it is told; the version the protocol profile
    // was observed with is sent.
    private const string ClientVersion = "1.0.0";

    public async ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!Owns(model.ProviderKey, model.BackendKey))
            return null;
        foreach (var entry in await ReadModelsAsync(cancellationToken).ConfigureAwait(false))
            if (string.Equals(Slug(entry), model.ModelName, StringComparison.Ordinal))
                return Describe(model, entry);
        return null;
    }

    public async IAsyncEnumerable<ModelDescriptor> ListModelsAsync(
        ModelQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!Owns(query.ProviderKey ?? "openai", query.BackendKey ?? backendKey))
            yield break;
        foreach (var entry in await ReadModelsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Slug(entry) is not { } slug)
                continue;
            var descriptor = Describe(new ModelKey("openai", backendKey, slug), entry);
            if (query.Matches(descriptor))
                yield return descriptor;
        }
    }

    internal ModelDescriptor Describe(ModelKey key, JsonNode entry)
    {
        var efforts = (entry["supported_reasoning_levels"] as JsonArray)?
            .Select(static level => Text(level?["effort"]) ?? Text(level))
            .OfType<string>()
            .ToArray();
        var inputs = (entry["input_modalities"] as JsonArray)?.Select(Text).OfType<string>().ToArray();
        var context = entry["context_window"] is JsonValue value && value.TryGetValue<long>(out var window) && window > 0
            ? window
            : (long?)null;
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = Text(entry["display_name"]) ?? key.ModelName,
            Limits = context is null ? null : new ModelLimits(context, null, null),
            Capabilities = efforts is null && inputs is null
                ? null
                : new ModelCapabilities
                {
                    Reasoning = efforts is null ? null : efforts.Length > 0,
                    ReasoningEfforts = efforts,
                    DefaultReasoningEffort = Text(entry["default_reasoning_level"]),
                    InputModalities = inputs
                }
        }.Attribute(SourceId, ModelFieldConfidence.Reported, time.GetUtcNow());
    }

    private bool Owns(string? providerKey, string? backend) =>
        string.Equals(providerKey, "openai", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(backend, backendKey, StringComparison.OrdinalIgnoreCase);

    private async ValueTask<IReadOnlyList<JsonNode>> ReadModelsAsync(CancellationToken cancellationToken)
    {
        var uri = new UriBuilder(modelsEndpoint) { Query = $"client_version={ClientVersion}" }.Uri;
        using var response = await http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync(OpenAICodexCatalogJsonContext.Default.JsonNode, cancellationToken)
            .ConfigureAwait(false);
        return body?["models"] is JsonArray models ? models.OfType<JsonNode>().ToArray() : [];
    }

    private static string? Slug(JsonNode entry) => Text(entry["slug"]) ?? Text(entry["id"]);

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    /// <summary>Signs each request with a request-time credential lease, and sends it only to the models endpoint.</summary>
    internal sealed class SigningHandler(ProviderCredentialBindingContext.RequestTime requestTime, Uri endpoint)
        : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri ?? throw new InvalidOperationException("A request URI is required.");
            if (request.Method != HttpMethod.Get ||
                !string.Equals(uri.GetLeftPart(UriPartial.Path), endpoint.GetLeftPart(UriPartial.Path), StringComparison.Ordinal))
                throw new InvalidOperationException("The Codex model catalog permits only reading the models endpoint.");
            await using var lease = await requestTime.Source.AcquireAsync(requestTime.Plan, cancellationToken).ConfigureAwait(false);
            if (lease.Credential is not ProviderCredential.SignedRequest signed)
                throw new InvalidOperationException("The experimental Codex backend requires a signed-request credential.");
            await signed.Lease.Signer.SignAsync(request, cancellationToken).ConfigureAwait(false);
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class OpenAICodexCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
