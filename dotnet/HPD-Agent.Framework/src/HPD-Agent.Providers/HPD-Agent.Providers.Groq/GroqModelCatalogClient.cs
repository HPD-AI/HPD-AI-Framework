using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace HPD.Agent.Providers.Groq;

/// <summary>
/// Groq's own model list, read from <c>/models</c>: the context window, the output cap when the entry has one, and
/// whether the model is still active.
/// </summary>
/// <remarks>
/// <para>
/// Groq lists nothing else (no capabilities or prices), and the list also holds speech and moderation models, which are
/// returned too since the entries do not say what they are. An entry with <c>active: false</c> has the lifecycle status
/// <c>inactive</c>. The list is read once and kept for <see cref="ListLifetime"/>.
/// </para>
/// <para>Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source <c>groq</c>.</para>
/// </remarks>
internal sealed class GroqModelCatalogClient(HttpClient http, Uri endpoint, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "groq";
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
        var context = Number(entry["context_window"]);
        var output = Number(entry["max_completion_tokens"]);
        var inactive = entry["active"] is JsonValue active && active.TryGetValue<bool>(out var isActive) && !isActive;
        var features = Strings(entry["supported_features"]);
        var inputs = Strings(entry["input_modalities"]);
        var outputs = Strings(entry["output_modalities"]);
        var pricing = entry["pricing"];
        var input = PerMillion(pricing?["prompt"]);
        var completion = PerMillion(pricing?["completion"]);
        var cacheRead = PerMillion(pricing?["input_cache_read"]);
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = Text(entry["name"]) ?? key.ModelName,
            Limits = context is null && output is null ? null : new ModelLimits(context, null, output),
            // Only the entries that list their features say what the model supports; the others leave it unknown.
            Capabilities = features is null && inputs is null && outputs is null
                ? null
                : new ModelCapabilities
                {
                    Tools = features?.Contains("tools"),
                    Reasoning = features?.Contains("reasoning"),
                    StructuredOutput = features?.Contains("structured_outputs"),
                    Attachments = inputs is null ? null : inputs.Contains("image") || inputs.Contains("file"),
                    InputModalities = inputs?.ToArray(),
                    OutputModalities = outputs?.ToArray()
                },
            Pricing = input is null && completion is null
                ? null
                : new ModelPricing
                {
                    Currency = "USD",
                    InputPerMillion = input,
                    OutputPerMillion = completion,
                    CacheReadPerMillion = cacheRead
                },
            Lifecycle = inactive ? new ModelLifecycle(null, null, "inactive", null) : null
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
            var body = await response.Content.ReadFromJsonAsync(GroqCatalogJsonContext.Default.JsonNode, cancellationToken)
                .ConfigureAwait(false);
            var models = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            if (body?["data"] is JsonArray data)
                foreach (var entry in data.OfType<JsonNode>())
                    if (entry["id"] is JsonValue id && id.TryGetValue<string>(out var name) && !string.IsNullOrEmpty(name))
                        models[name] = entry;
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

    private static HashSet<string>? Strings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(Text).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

    // Prices are strings of USD per token. A zero is read as "not priced", not as free.
    private static decimal? PerMillion(JsonNode? node) =>
        Text(node) is { } text &&
        decimal.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var perToken) &&
        perToken > 0
            ? decimal.Round(perToken * 1_000_000m, 6)
            : null;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class GroqCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
