using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace HPD.Agent.Providers.GoogleAI;

/// <summary>
/// The Gemini API's own model catalog: the token limits and thinking support <c>models.get</c> reports for a model.
/// </summary>
/// <remarks>
/// <para>
/// Gemini states an input limit and an output limit, not a combined window, so the descriptor sets
/// <see cref="ModelLimits.InputTokens"/> and <see cref="ModelLimits.OutputTokens"/> and leaves the context window to
/// other sources. A model that only embeds is described as producing embeddings.
/// </para>
/// <para>Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source <c>google-ai</c>.</para>
/// </remarks>
internal sealed class GoogleAIModelCatalogClient(HttpClient http, Uri apiRoot, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "google-ai";
    internal static readonly Uri DefaultEndpoint = new("https://generativelanguage.googleapis.com/");

    public async ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!string.Equals(model.ProviderKey, SourceId, StringComparison.OrdinalIgnoreCase))
            return null;
        var name = model.ModelName.StartsWith("models/", StringComparison.Ordinal) ? model.ModelName : "models/" + model.ModelName;
        using var response = await http.GetAsync(new Uri(apiRoot, Uri.EscapeDataString(name).Replace("%2F", "/")), cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        var entry = await response.Content.ReadFromJsonAsync(GoogleAICatalogJsonContext.Default.JsonNode, cancellationToken)
            .ConfigureAwait(false);
        return entry is null ? null : Describe(model, entry);
    }

    public async IAsyncEnumerable<ModelDescriptor> ListModelsAsync(
        ModelQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.ProviderKey is not null && !string.Equals(query.ProviderKey, SourceId, StringComparison.OrdinalIgnoreCase) ||
            query.BackendKey is not null && !string.Equals(query.BackendKey, backendKey, StringComparison.OrdinalIgnoreCase))
            yield break;
        string? pageToken = null;
        do
        {
            var path = "models?pageSize=1000" + (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken));
            using var response = await http.GetAsync(new Uri(apiRoot, path), cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync(GoogleAICatalogJsonContext.Default.JsonNode, cancellationToken)
                .ConfigureAwait(false);
            if (page?["models"] is JsonArray models)
                foreach (var entry in models.OfType<JsonNode>())
                {
                    if (Text(entry["name"]) is not { } name)
                        continue;
                    var descriptor = Describe(new ModelKey(SourceId, backendKey, name["models/".Length..]), entry);
                    if (query.Matches(descriptor))
                        yield return descriptor;
                }
            pageToken = Text(page?["nextPageToken"]);
        }
        while (pageToken is not null);
    }

    internal ModelDescriptor Describe(ModelKey key, JsonNode entry)
    {
        var input = Number(entry["inputTokenLimit"]);
        var output = Number(entry["outputTokenLimit"]);
        var methods = entry["supportedGenerationMethods"] is JsonArray array
            ? array.Select(Text).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : null;
        var embedsOnly = methods is not null && !methods.Contains("generateContent") &&
            (methods.Contains("embedContent") || methods.Contains("embedText"));
        bool? thinking = entry["thinking"] is JsonValue value && value.TryGetValue<bool>(out var thinks) ? thinks : null;
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = Text(entry["displayName"]) ?? key.ModelName,
            Limits = input is null && output is null ? null : new ModelLimits(null, input, output),
            Capabilities = thinking is null && !embedsOnly && entry["temperature"] is null
                ? null
                : new ModelCapabilities
                {
                    Reasoning = thinking,
                    Temperature = entry["temperature"] is null ? null : true,
                    OutputModalities = embedsOnly ? ["embedding"] : null
                }
        }.Attribute(SourceId, ModelFieldConfidence.Reported, time.GetUtcNow());
    }

    /// <summary>The API root for a version: <c>https://generativelanguage.googleapis.com/v1beta/</c>.</summary>
    internal static Uri ApiRoot(Uri? endpoint, string apiVersion)
    {
        var root = (endpoint ?? DefaultEndpoint).AbsoluteUri.TrimEnd('/');
        var version = apiVersion.Trim('/');
        if (!root.EndsWith("/" + version, StringComparison.OrdinalIgnoreCase))
            root += "/" + version;
        return new Uri(root + "/", UriKind.Absolute);
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class GoogleAICatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
