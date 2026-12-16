using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace HPD.Agent.Providers.Venice;

/// <summary>
/// Venice's own text-model catalog, read from <c>/models?type=text</c>: context window, completion cap, prices,
/// capabilities and reasoning-effort options.
/// </summary>
/// <remarks>
/// The list is read once and kept for <see cref="ListLifetime"/>. Prices are already USD per million tokens (the
/// <c>diem</c> currency is ignored). An offline model has status <c>offline</c>; a model with a scheduled deprecation
/// has status <c>deprecated</c>. Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source
/// <c>venice</c>.
/// </remarks>
internal sealed class VeniceModelCatalogClient(HttpClient http, Uri endpoint, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "venice";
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
        var spec = entry["model_spec"];
        var caps = spec?["capabilities"] as JsonObject;
        var context = Number(spec?["availableContextTokens"]) ?? Number(entry["context_length"]);
        var output = Number(spec?["maxCompletionTokens"]);
        var pricing = spec?["pricing"];
        var input = Usd(pricing?["input"]);
        var completion = Usd(pricing?["output"]);
        var cacheRead = Usd(pricing?["cache_input"]);
        var cacheWrite = Usd(pricing?["cache_write"]);
        var created = Number(entry["created"]);
        var efforts = caps?["reasoningEffortOptions"] is JsonArray options
            ? options.Select(Text).OfType<string>().ToArray()
            : null;
        var offline = Flag(spec?["offline"]) == true;
        var deprecated = spec?["deprecation"] is JsonObject deprecation && Text(deprecation["date"]) is not null;
        // Venice documents "deprecation.date" as the day a scheduled model is removed (7-15 days' notice, then 404 or a remap).
        var shutdown = spec?["deprecation"] is JsonObject removal ? ShutdownDate(removal["date"]) : null;
        var inputs = new List<string> { "text" };
        if (Flag(caps?["supportsVision"]) == true) inputs.Add("image");
        if (Flag(caps?["supportsAudioInput"]) == true) inputs.Add("audio");
        if (Flag(caps?["supportsVideoInput"]) == true) inputs.Add("video");
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = Text(spec?["name"]) ?? key.ModelName,
            Limits = context is null && output is null ? null : new ModelLimits(context, null, output),
            Capabilities = caps is null
                ? null
                : new ModelCapabilities
                {
                    Tools = Flag(caps["supportsFunctionCalling"]),
                    Reasoning = Flag(caps["supportsReasoning"]),
                    ReasoningEfforts = efforts is { Length: > 0 } ? efforts : null,
                    DefaultReasoningEffort = Text(caps["defaultReasoningEffort"]),
                    StructuredOutput = Flag(caps["supportsResponseSchema"]),
                    Attachments = inputs.Count > 1,
                    InputModalities = inputs.ToArray(),
                    OutputModalities = ["text"]
                },
            Pricing = input is null && completion is null && cacheRead is null && cacheWrite is null
                ? null
                : new ModelPricing
                {
                    Currency = "USD",
                    InputPerMillion = input,
                    OutputPerMillion = completion,
                    CacheReadPerMillion = cacheRead,
                    CacheWritePerMillion = cacheWrite,
                    Tiers = ExtendedTier(pricing?["extended"])
                },
            Lifecycle = created is null && !offline && !deprecated
                ? null
                : new ModelLifecycle(
                    null,
                    created is null ? null : DateTimeOffset.FromUnixTimeSeconds(created.Value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    offline ? "offline" : deprecated ? "deprecated" : null,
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
            using var response = await http.GetAsync(new Uri(endpoint, "models?type=text"), cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync(VeniceCatalogJsonContext.Default.JsonNode, cancellationToken)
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

    // Only the leading yyyy-MM-dd of an ISO 8601 timestamp is kept, and only when it is a real calendar date.
    private static string? ShutdownDate(JsonNode? node) =>
        Text(node) is { Length: >= 10 } text &&
        DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;

    private static bool? Flag(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    // Above a context threshold Venice charges a second rate (32 of 141 models in the capture).
    private static IReadOnlyList<ModelPricingTier>? ExtendedTier(JsonNode? extended)
    {
        if (extended is not JsonObject tier || Number(tier["context_token_threshold"]) is not { } threshold)
            return null;
        var input = Usd(tier["input"]);
        var output = Usd(tier["output"]);
        var cacheRead = Usd(tier["cache_input"]);
        var cacheWrite = Usd(tier["cache_write"]);
        if (input is null && output is null && cacheRead is null && cacheWrite is null)
            return null;
        return
        [
            new ModelPricingTier
            {
                Kind = "context",
                Threshold = threshold,
                InputPerMillion = input,
                OutputPerMillion = output,
                CacheReadPerMillion = cacheRead,
                CacheWritePerMillion = cacheWrite
            }
        ];
    }

    // Venice reports { "usd": 5, "diem": 5 }: USD per million tokens already.
    private static decimal? Usd(JsonNode? node) =>
        node?["usd"] is JsonValue value && value.TryGetValue<decimal>(out var usd) && usd >= 0 ? decimal.Round(usd, 6) : null;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class VeniceCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
