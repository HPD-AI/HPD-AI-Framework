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

namespace HPD.Agent.Providers.DeepInfra;

/// <summary>
/// DeepInfra's own model catalog, read from its native <c>/models/list</c> route: the context size, token prices and the
/// capability tags it lists for each model.
/// </summary>
/// <remarks>
/// <para>
/// The route lies at the host root, beside the OpenAI-compatible <c>/v1/openai</c> chat route, and returns one array. The
/// list is read once and kept for <see cref="ListLifetime"/>. <c>max_tokens</c> is the model's context size (it is
/// 1,000,000 for a million-token model), so it maps to the context window. Prices are cents per token, converted to USD
/// per million tokens (x 10,000). A <c>deprecated</c> timestamp marks the model <c>deprecated</c>. Listing leaves out
/// entries whose own <c>type</c> is not <c>text-generation</c> (embeddings, image, speech and the like).
/// </para>
/// <para>Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source <c>deepinfra</c>.</para>
/// </remarks>
internal sealed class DeepInfraModelCatalogClient(HttpClient http, Uri nativeRoot, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "deepinfra";
    internal const string TextGeneration = "text-generation";
    internal static readonly TimeSpan ListLifetime = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (IReadOnlyDictionary<string, JsonNode> Models, DateTimeOffset ReadAt)? _list;

    /// <summary>The native API root for a chat endpoint such as <c>https://api.deepinfra.com/v1/openai/</c>.</summary>
    internal static Uri NativeRoot(Uri endpoint) => new(Origin(endpoint, "/v1/openai", "/v1") + "/", UriKind.Absolute);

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
            if (Text(entry["type"]) is { } type && type != TextGeneration)
                continue;
            var descriptor = Describe(new ModelKey(SourceId, backendKey, id), entry);
            if (query.Matches(descriptor))
                yield return descriptor;
        }
    }

    internal ModelDescriptor Describe(ModelKey key, JsonNode entry)
    {
        var tags = entry["tags"] is JsonArray array
            ? array.Select(Text).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var type = Text(entry["type"]);
        var chat = type == TextGeneration;
        var context = Number(entry["max_tokens"]);
        var pricing = entry["pricing"] as JsonObject;
        var priced = pricing is not null && Text(pricing["type"]) == "tokens";
        var input = priced ? PerMillion(pricing!["cents_per_input_token"]) : null;
        var output = priced ? PerMillion(pricing!["cents_per_output_token"]) : null;
        var created = Text(entry["create_ts"]) is { } createdText &&
            DateTimeOffset.TryParse(createdText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when)
            ? when.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
        var deprecated = entry["deprecated"] is JsonValue flag &&
            (flag.TryGetValue<long>(out var stamp) && stamp > 0 || flag.TryGetValue<bool>(out var on) && on);
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = key.ModelName,
            Limits = context is null ? null : new ModelLimits(context, null, null),
            Capabilities = tags is null && !chat
                ? null
                : new ModelCapabilities
                {
                    // The tags are positive flags: a tag says yes, its absence only says it is not stated.
                    Tools = Has(tags, "tools"),
                    Reasoning = Has(tags, "reasoning") ? true : Has(tags, "non-reasoning") ? false : null,
                    StructuredOutput = Has(tags, "structured-output") || Has(tags, "structured_output") ? true : null,
                    Attachments = Has(tags, "multimodal") ? true : null,
                    InputModalities = Has(tags, "input-video") || Has(tags, "input-audio")
                        ? new[] { "text" }
                            .Concat(Has(tags, "input-audio") ? new[] { "audio" } : [])
                            .Concat(Has(tags, "input-video") ? new[] { "video" } : [])
                            .ToArray()
                        : null,
                    OutputModalities = chat ? new[] { "text" } : null
                },
            Pricing = input is null && output is null
                ? null
                : new ModelPricing { Currency = "USD", InputPerMillion = input, OutputPerMillion = output },
            Lifecycle = created is null && !deprecated
                ? null
                : new ModelLifecycle(null, created, deprecated ? "deprecated" : null, null)
        }.Attribute(SourceId, ModelFieldConfidence.Reported, time.GetUtcNow());
    }

    private static bool Has(HashSet<string>? tags, string tag) => tags is not null && tags.Contains(tag);

    private async ValueTask<IReadOnlyDictionary<string, JsonNode>> ReadModelsAsync(CancellationToken cancellationToken)
    {
        if (_list is { } fresh && time.GetUtcNow() - fresh.ReadAt < ListLifetime)
            return fresh.Models;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_list is { } current && time.GetUtcNow() - current.ReadAt < ListLifetime)
                return current.Models;
            using var response = await http.GetAsync(new Uri(nativeRoot, "models/list"), cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync(DeepInfraCatalogJsonContext.Default.JsonNode, cancellationToken)
                .ConfigureAwait(false);
            var models = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            if (body is JsonArray data)
                foreach (var entry in data.OfType<JsonNode>())
                    if (Text(entry["model_name"]) is { } id)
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

    // Prices are numbers of US cents per token: x 1,000,000 tokens / 100 cents per dollar.
    private static decimal? PerMillion(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<double>(out var cents) && cents >= 0 && double.IsFinite(cents)
            ? decimal.Round((decimal)cents * 10_000m, 6)
            : null;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class DeepInfraCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
