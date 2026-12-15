using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace HPD.Agent.Providers.Cerebras;

/// <summary>
/// Cerebras's own model catalog, read from its public model list: context and completion limits, prices and the
/// capabilities each model declares.
/// </summary>
/// <remarks>
/// <para>
/// The list is read once and kept for <see cref="ListLifetime"/>. Prices are strings of USD per token and are
/// converted to USD per million tokens. A creation time of 0 means unknown. A deprecated model has status
/// <c>deprecated</c> and a preview model <c>preview</c>.
/// </para>
/// <para>
/// The public list sits at <c>/public/v1/models</c>, outside the chat <c>/v1/</c> route, so <see cref="PublicRoute"/>
/// derives it from the endpoint by dropping its trailing <c>/v1</c>; an endpoint overridden to a gateway keeps the
/// gateway's path prefix. Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source <c>cerebras</c>.
/// </para>
/// </remarks>
internal sealed class CerebrasModelCatalogClient(HttpClient http, Uri modelsUri, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "cerebras";
    internal static readonly TimeSpan ListLifetime = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (IReadOnlyDictionary<string, JsonNode> Models, DateTimeOffset ReadAt)? _list;

    public async ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!string.Equals(model.ProviderKey, SourceId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(model.BackendKey, backendKey, StringComparison.OrdinalIgnoreCase))
            return null;
        var models = await ReadModelsAsync(cancellationToken).ConfigureAwait(false);
        return models.TryGetValue(model.ModelName, out var entry) ? Describe(model, entry) : null;
    }

    public async IAsyncEnumerable<ModelDescriptor> ListModelsAsync(
        ModelQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.ProviderKey is not null && !string.Equals(query.ProviderKey, SourceId, StringComparison.OrdinalIgnoreCase) ||
            query.BackendKey is not null && !string.Equals(query.BackendKey, backendKey, StringComparison.OrdinalIgnoreCase))
            yield break;
        var models = await ReadModelsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (id, entry) in models.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            var descriptor = Describe(new ModelKey(SourceId, backendKey, id), entry);
            if (query.Matches(descriptor))
                yield return descriptor;
        }
    }

    internal ModelDescriptor Describe(ModelKey key, JsonNode entry)
    {
        var context = Number(entry["limits"]?["max_context_length"]);
        var output = Number(entry["limits"]?["max_completion_tokens"]);
        var flags = entry["capabilities"] as JsonObject;
        var modality = Text(entry["architecture"]?["modality"]);
        var vision = Flag(flags?["vision"]);
        var pricing = entry["pricing"] as JsonObject;
        var created = Number(entry["created"]);
        var deprecated = Flag(entry["deprecated"]) == true;
        var preview = Flag(entry["preview"]) == true;
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = Text(entry["name"]) ?? key.ModelName,
            Limits = context is null && output is null ? null : new ModelLimits(context, null, output),
            Capabilities = flags is null && modality is null
                ? null
                : new ModelCapabilities
                {
                    Tools = Flag(flags?["tools"]) ?? Flag(flags?["function_calling"]),
                    Reasoning = Flag(flags?["reasoning"]),
                    StructuredOutput = Flag(flags?["structured_outputs"]),
                    Attachments = vision,
                    InputModalities = modality is null ? null : vision == true || modality.Contains("vision") ? ["text", "image"] : ["text"],
                    OutputModalities = modality is null ? null : ["text"]
                },
            Pricing = pricing is null || PerMillion(pricing["prompt"]) is null && PerMillion(pricing["completion"]) is null
                ? null
                : new ModelPricing
                {
                    Currency = "USD",
                    InputPerMillion = PerMillion(pricing["prompt"]),
                    OutputPerMillion = PerMillion(pricing["completion"])
                },
            Lifecycle = created is null && !deprecated && !preview
                ? null
                : new ModelLifecycle(
                    null,
                    created is null ? null : DateTimeOffset.FromUnixTimeSeconds(created.Value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    deprecated ? "deprecated" : preview ? "preview" : null,
                    null)
        }.Attribute(SourceId, ModelFieldConfidence.Reported, time.GetUtcNow());
    }

    private async ValueTask<IReadOnlyDictionary<string, JsonNode>> ReadModelsAsync(CancellationToken cancellationToken)
    {
        if (_list is { } fresh && time.GetUtcNow() - fresh.ReadAt < ListLifetime)
            return fresh.Models;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_list is { } current && time.GetUtcNow() - current.ReadAt < ListLifetime)
                return current.Models;
            using var response = await http.GetAsync(modelsUri, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync(CerebrasCatalogJsonContext.Default.JsonNode, cancellationToken)
                .ConfigureAwait(false);
            var models = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            if (body?["data"] is JsonArray data)
                foreach (var entry in data.OfType<JsonNode>())
                    if (Text(entry["id"]) is { } id)
                        models[id] = entry;
            _list = (models, time.GetUtcNow());
            return models;
        }
        catch (HttpRequestException) when (_list is not null)
        {
            // The host is unreachable: keep describing from the list already read, and try again in a minute
            // instead of failing every caller until it is back.
            var stale = _list.Value.Models;
            _list = (stale, time.GetUtcNow() - ListLifetime + TimeSpan.FromMinutes(1));
            return stale;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;

    private static bool? Flag(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    // Prices are strings of USD per token. A zero is read as "not priced", not as free: a false "free" would make
    // any budget look unbounded, while an unknown price is visibly unknown.
    private static decimal? PerMillion(JsonNode? node) =>
        Text(node) is { } text &&
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var perToken) &&
        perToken > 0
            ? decimal.Round(perToken * 1_000_000m, 6)
            : null;

    /// <summary>The public model list for an endpoint: <c>https://host/v1/</c> gives <c>https://host/public/v1/models</c>.</summary>
    internal static Uri PublicRoute(Uri endpoint) =>
        new(Origin(endpoint, "/v1") + "/public/v1/models", UriKind.Absolute);

    /// <summary>
    /// The endpoint's origin and any path prefix a gateway adds before the provider's own route: the trailing
    /// <paramref name="suffixes"/> (the first that matches) are removed, the rest kept, so
    /// <c>https://gw.example/team/v1/</c> gives <c>https://gw.example/team</c>.
    /// </summary>
    private static string Origin(Uri endpoint, params string[] suffixes)
    {
        var path = endpoint.AbsolutePath.TrimEnd('/');
        foreach (var suffix in suffixes)
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[..^suffix.Length];
                break;
            }
        return endpoint.GetLeftPart(UriPartial.Authority) + path;
    }

}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class CerebrasCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
