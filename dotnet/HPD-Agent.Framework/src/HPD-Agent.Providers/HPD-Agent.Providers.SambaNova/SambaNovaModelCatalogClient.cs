using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace HPD.Agent.Providers.SambaNova;

/// <summary>
/// SambaNova's own model catalog, read from its <c>/models</c> list: context length, completion cap and prices.
/// </summary>
/// <remarks>
/// The list is read once and kept for <see cref="ListLifetime"/>. Prices are strings of USD per token (input, output,
/// cache read and cache write) and are converted to USD per million tokens. The completion cap is kept as reported,
/// even where it equals the context length. Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with
/// source <c>sambanova</c>.
/// </remarks>
internal sealed class SambaNovaModelCatalogClient(HttpClient http, Uri endpoint, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "sambanova";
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
        var context = Number(entry["context_length"]);
        var output = Number(entry["max_completion_tokens"]);
        var pricing = entry["pricing"] as JsonObject;
        var input = PerMillion(pricing?["prompt"]);
        var completion = PerMillion(pricing?["completion"]);
        var cacheRead = PerMillion(pricing?["input_cache_read"]);
        var cacheWrite = PerMillion(pricing?["input_cache_write"]);
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = key.ModelName,
            Limits = context is null && output is null ? null : new ModelLimits(context, null, output),
            Pricing = input is null && completion is null && cacheRead is null && cacheWrite is null
                ? null
                : new ModelPricing
                {
                    Currency = "USD",
                    InputPerMillion = input,
                    OutputPerMillion = completion,
                    CacheReadPerMillion = cacheRead,
                    CacheWritePerMillion = cacheWrite
                }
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
            var body = await response.Content.ReadFromJsonAsync(SambaNovaCatalogJsonContext.Default.JsonNode, cancellationToken)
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
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class SambaNovaCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
