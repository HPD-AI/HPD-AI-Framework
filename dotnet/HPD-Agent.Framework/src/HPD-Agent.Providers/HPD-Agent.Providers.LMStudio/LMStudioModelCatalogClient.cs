using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace HPD.Agent.Providers.LMStudio;

/// <summary>
/// The model catalog of one LM Studio server: the models it has downloaded, with the details its REST API reports.
/// </summary>
/// <remarks>
/// <para>
/// The context window is the one the model is loaded with when it is loaded, because that is the one the server
/// works with; otherwise it is the model's maximum context length.
/// </para>
/// <para>
/// The client reads <c>/api/v0/models</c> and, where a server has no such route, <c>/api/v1/models</c>. Both lie
/// beside the OpenAI-compatible <c>/v1</c> route, at the server's root. Every value is labelled
/// <see cref="ModelFieldConfidence.Reported"/> with source <c>lmstudio</c>.
/// </para>
/// </remarks>
internal sealed class LMStudioModelCatalogClient(HttpClient http, Uri serverRoot, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "lmstudio";

    public async ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!string.Equals(model.ProviderKey, SourceId, StringComparison.OrdinalIgnoreCase))
            return null;
        foreach (var entry in await ReadModelsAsync(cancellationToken).ConfigureAwait(false))
            if (string.Equals(Id(entry), model.ModelName, StringComparison.Ordinal))
                return Describe(model, entry);
        return null;
    }

    public async IAsyncEnumerable<ModelDescriptor> ListModelsAsync(
        ModelQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.ProviderKey is not null && !string.Equals(query.ProviderKey, SourceId, StringComparison.OrdinalIgnoreCase) ||
            query.BackendKey is not null && !string.Equals(query.BackendKey, backendKey, StringComparison.OrdinalIgnoreCase))
            yield break;
        var entries = await ReadModelsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var entry in entries.OrderBy(Id, StringComparer.Ordinal))
        {
            if (Id(entry) is not { } id)
                continue;
            var descriptor = Describe(new ModelKey(SourceId, backendKey, id), entry);
            if (query.Matches(descriptor))
                yield return descriptor;
        }
    }

    /// <summary>Describes one entry of either API version.</summary>
    internal ModelDescriptor Describe(ModelKey key, JsonNode entry)
    {
        // v0: loaded_context_length on the entry. v1: the config of the first loaded instance.
        var loaded = Number(entry["loaded_context_length"]) ??
            (entry["loaded_instances"] as JsonArray)?.Select(static instance => Number(instance?["config"]?["context_length"]))
                .FirstOrDefault(static value => value is not null);
        var context = loaded ?? Number(entry["max_context_length"]);
        var type = Text(entry["type"]);
        var vision = type == "vlm" || entry["capabilities"]?["vision"] is JsonValue v && v.TryGetValue<bool>(out var hasVision) && hasVision;
        bool? tools = entry["capabilities"] switch
        {
            JsonArray names => names.Any(static name => Text(name) == "tool_use"),
            JsonObject flags => flags["trained_for_tool_use"] is JsonValue t && t.TryGetValue<bool>(out var trained) && trained,
            _ => null
        };
        var embedding = type is "embeddings" or "embedding";
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = Text(entry["display_name"]) ?? key.ModelName,
            Limits = context is null ? null : new ModelLimits(context, null, null),
            Capabilities = type is null && tools is null
                ? null
                : new ModelCapabilities
                {
                    Tools = tools,
                    InputModalities = vision ? ["text", "image"] : ["text"],
                    OutputModalities = embedding ? ["embedding"] : ["text"]
                },
            Lifecycle = (Text(entry["arch"]) ?? Text(entry["architecture"])) is { } family
                ? new ModelLifecycle(family, null, null, true)
                : null
        }.Attribute(SourceId, ModelFieldConfidence.Reported, time.GetUtcNow());
    }

    private async ValueTask<IReadOnlyList<JsonNode>> ReadModelsAsync(CancellationToken cancellationToken)
    {
        using (var response = await http.GetAsync(new Uri(serverRoot, "api/v0/models"), cancellationToken).ConfigureAwait(false))
        {
            if (response.StatusCode != HttpStatusCode.NotFound)
            {
                response.EnsureSuccessStatusCode();
                var body = await ReadAsync(response, cancellationToken).ConfigureAwait(false);
                return Entries(body?["data"]);
            }
        }
        using var current = await http.GetAsync(new Uri(serverRoot, "api/v1/models"), cancellationToken).ConfigureAwait(false);
        current.EnsureSuccessStatusCode();
        var models = await ReadAsync(current, cancellationToken).ConfigureAwait(false);
        return Entries(models?["models"] ?? models?["data"]);
    }

    private static ValueTask<JsonNode?> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        new(response.Content.ReadFromJsonAsync(LMStudioCatalogJsonContext.Default.JsonNode, cancellationToken));

    private static IReadOnlyList<JsonNode> Entries(JsonNode? node) =>
        node is JsonArray array ? array.OfType<JsonNode>().ToArray() : [];

    private static string? Id(JsonNode entry) => Text(entry["id"]) ?? Text(entry["key"]);

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;

    /// <summary>The server root for an OpenAI-compatible endpoint: <c>http://host:1234/v1/</c> gives <c>http://host:1234/</c>.</summary>
    internal static Uri ServerRoot(Uri endpoint)
    {
        var text = endpoint.AbsoluteUri.TrimEnd('/');
        if (text.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            text = text[..^3];
        return new Uri(text + "/", UriKind.Absolute);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class LMStudioCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
