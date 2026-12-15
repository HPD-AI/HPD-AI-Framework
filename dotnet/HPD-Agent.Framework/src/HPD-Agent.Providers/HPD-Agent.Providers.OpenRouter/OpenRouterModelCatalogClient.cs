using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace HPD.Agent.Providers.OpenRouter;

/// <summary>
/// OpenRouter's own model catalog: every model it routes, with the context length, output cap, prices and request
/// parameters its <c>/models</c> endpoint lists.
/// </summary>
/// <remarks>
/// <para>
/// The list is read once and kept for <see cref="ListLifetime"/>, since it holds every model. A variant such as
/// <c>:nitro</c> that the list does not name is described by its base model. Prices are converted from USD per token to
/// USD per million tokens; a negative price (a router whose price depends on the model it picks) is left out.
/// </para>
/// <para>Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source <c>openrouter</c>.</para>
/// </remarks>
internal sealed class OpenRouterModelCatalogClient(HttpClient http, Uri endpoint, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "openrouter";
    internal static readonly TimeSpan ListLifetime = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (IReadOnlyDictionary<string, JsonNode> Models, DateTimeOffset ReadAt)? _list;

    public async ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!string.Equals(model.ProviderKey, SourceId, StringComparison.OrdinalIgnoreCase))
            return null;
        var models = await ReadModelsAsync(cancellationToken).ConfigureAwait(false);
        if (models.TryGetValue(model.ModelName, out var entry) ||
            model.ModelName.IndexOf(':') is > 0 and var colon && models.TryGetValue(model.ModelName[..colon], out entry))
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
        var parameters = Strings(entry["supported_parameters"]);
        var inputs = Strings(entry["architecture"]?["input_modalities"]);
        var outputs = Strings(entry["architecture"]?["output_modalities"]);
        var context = Number(entry["context_length"]) ?? Number(entry["top_provider"]?["context_length"]);
        var output = Number(entry["top_provider"]?["max_completion_tokens"]);
        var pricing = entry["pricing"] as JsonObject;
        var created = Number(entry["created"]);
        var shutdown = ShutdownDate(entry["expiration_date"]);
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = Text(entry["name"]) ?? key.ModelName,
            Limits = context is null && output is null ? null : new ModelLimits(context, null, output),
            Capabilities = parameters is null && inputs is null && outputs is null
                ? null
                : new ModelCapabilities
                {
                    Tools = parameters?.Contains("tools"),
                    Reasoning = parameters?.Contains("reasoning"),
                    Temperature = parameters?.Contains("temperature"),
                    StructuredOutput = parameters is null ? null
                        : parameters.Contains("structured_outputs") || parameters.Contains("response_format"),
                    Attachments = inputs is null ? null : inputs.Contains("image") || inputs.Contains("file"),
                    InputModalities = inputs?.ToArray(),
                    OutputModalities = outputs?.ToArray()
                },
            Pricing = pricing is null || PerMillion(pricing["prompt"]) is null && PerMillion(pricing["completion"]) is null
                ? null
                : new ModelPricing
                {
                    Currency = "USD",
                    InputPerMillion = PerMillion(pricing["prompt"]),
                    OutputPerMillion = PerMillion(pricing["completion"]),
                    ReasoningPerMillion = PerMillion(pricing["internal_reasoning"]) is > 0 and var reasoning ? reasoning : null,
                    CacheReadPerMillion = PerMillion(pricing["input_cache_read"]),
                    CacheWritePerMillion = PerMillion(pricing["input_cache_write"])
                },
            Lifecycle = created is null && shutdown is null
                ? null
                : new ModelLifecycle(
                    null,
                    created is null
                        ? null
                        : DateTimeOffset.FromUnixTimeSeconds(created.Value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    shutdown is null ? null : "deprecated",
                    null,
                    shutdown)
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
            using var response = await http.GetAsync(new Uri(endpoint, "models"), cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync(OpenRouterCatalogJsonContext.Default.JsonNode, cancellationToken)
                .ConfigureAwait(false);
            var models = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            if (body?["data"] is JsonArray data)
                foreach (var entry in data.OfType<JsonNode>())
                    if (Text(entry["id"]) is { } id)
                        models[id] = entry;
            _list = (models, time.GetUtcNow());
            return models;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static HashSet<string>? Strings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(Text).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    // "expiration_date" is the day the model stops being served; only its leading yyyy-MM-dd is kept.
    private static string? ShutdownDate(JsonNode? node) =>
        Text(node) is { Length: >= 10 } text &&
        DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;

    // Prices are strings of USD per token.
    private static decimal? PerMillion(JsonNode? node) =>
        Text(node) is { } text &&
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var perToken) &&
        perToken >= 0
            ? decimal.Round(perToken * 1_000_000m, 6)
            : null;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class OpenRouterCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
