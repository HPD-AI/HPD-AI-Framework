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

namespace HPD.Agent.Providers.Xai;

/// <summary>
/// xAI's own language-model catalog, read from <c>/language-models</c> beside the chat route: context length, prices,
/// modalities and reasoning efforts.
/// </summary>
/// <remarks>
/// <para>
/// xAI lists prices as integers of USD cents per 100 million tokens, so a value is divided by 10,000 to give USD per
/// million tokens (<c>20000</c> is $2.00). A price of zero is left out. The long-context price tier is not mapped. A
/// model may also be requested by one of its <c>aliases</c>, which describe the same entry. The list is read once and
/// kept for <see cref="ListLifetime"/>.
/// </para>
/// <para>Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source <c>xai</c>.</para>
/// </remarks>
internal sealed class XaiModelCatalogClient(HttpClient http, Uri endpoint, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "xai";
    internal static readonly TimeSpan ListLifetime = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (IReadOnlyDictionary<string, JsonNode> Models, IReadOnlyDictionary<string, JsonNode> Aliases, DateTimeOffset ReadAt)? _list;

    public async ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!string.Equals(model.ProviderKey, SourceId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(model.BackendKey, backendKey, StringComparison.OrdinalIgnoreCase))
            return null;
        var (models, aliases, _) = await ReadModelsAsync(cancellationToken).ConfigureAwait(false);
        if (models.TryGetValue(model.ModelName, out var entry) || aliases.TryGetValue(model.ModelName, out entry))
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
        var (models, _, _) = await ReadModelsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (id, entry) in models.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            var descriptor = Describe(new ModelKey(SourceId, backendKey, id), entry);
            if (query.Matches(descriptor))
                yield return descriptor;
        }
    }

    internal ModelDescriptor Describe(ModelKey key, JsonNode entry)
    {
        var inputs = Strings(entry["input_modalities"]);
        var outputs = Strings(entry["output_modalities"]);
        var efforts = Strings(entry["capabilities"]?["reasoning_effort"]);
        var defaultEffort = Text(entry["capabilities"]?["default_reasoning_effort"]);
        var context = Number(entry["context_length"]);
        var input = PerMillion(entry["prompt_text_token_price"]);
        var output = PerMillion(entry["completion_text_token_price"]);
        var cached = PerMillion(entry["cached_prompt_text_token_price"]);
        var created = Number(entry["created"]);
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = key.ModelName,
            Limits = context is null ? null : new ModelLimits(context, null, null),
            Capabilities = inputs is null && outputs is null && efforts is null && defaultEffort is null
                ? null
                : new ModelCapabilities
                {
                    Reasoning = efforts is { Count: > 0 } || defaultEffort is not null ? true : null,
                    ReasoningEfforts = efforts is { Count: > 0 } ? efforts.ToArray() : null,
                    DefaultReasoningEffort = defaultEffort,
                    Attachments = inputs is null ? null : inputs.Contains("image") || inputs.Contains("file"),
                    InputModalities = inputs?.ToArray(),
                    OutputModalities = outputs?.ToArray()
                },
            Pricing = input is null && output is null
                ? null
                : new ModelPricing
                {
                    Currency = "USD",
                    InputPerMillion = input,
                    OutputPerMillion = output,
                    CacheReadPerMillion = cached,
                    Tiers = LongContextTier(entry)
                },
            Lifecycle = created is null
                ? null
                : new ModelLifecycle(
                    null,
                    DateTimeOffset.FromUnixTimeSeconds(created.Value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    null,
                    null)
        }.Attribute(SourceId, ModelFieldConfidence.Reported, time.GetUtcNow());
    }

    private async ValueTask<(IReadOnlyDictionary<string, JsonNode> Models, IReadOnlyDictionary<string, JsonNode> Aliases, DateTimeOffset ReadAt)>
        ReadModelsAsync(CancellationToken cancellationToken)
    {
        if (_list is { } fresh && time.GetUtcNow() - fresh.ReadAt < ListLifetime)
            return fresh;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_list is { } current && time.GetUtcNow() - current.ReadAt < ListLifetime)
                return current;
            using var response = await http.GetAsync(new Uri(endpoint, "language-models"), cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync(XaiCatalogJsonContext.Default.JsonNode, cancellationToken)
                .ConfigureAwait(false);
            var models = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            var aliases = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            if (body?["models"] is JsonArray data)
                foreach (var entry in data.OfType<JsonNode>())
                    if (Text(entry["id"]) is { } id)
                    {
                        models[id] = entry;
                        foreach (var alias in Strings(entry["aliases"]) ?? [])
                            aliases.TryAdd(alias, entry);
                    }
            var read = (models, aliases, time.GetUtcNow());
            _list = read;
            return read;
        }
        catch (HttpRequestException) when (_list is not null)
        {
            // The host is unreachable: keep describing from the list already read, and try again in a minute
            // instead of failing every caller until it is back.
            var stale = _list.Value;
            _list = (stale.Models, stale.Aliases, time.GetUtcNow() - ListLifetime + TimeSpan.FromMinutes(1));
            return stale;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Past long_context_threshold tokens xAI charges the *_long_context rates (7 of 7 models in the capture).
    private static IReadOnlyList<ModelPricingTier>? LongContextTier(JsonNode entry)
    {
        if (Number(entry["long_context_threshold"]) is not { } threshold)
            return null;
        var input = PerMillion(entry["prompt_text_token_price_long_context"]);
        var output = PerMillion(entry["completion_text_token_price_long_context"]);
        var cached = PerMillion(entry["cached_prompt_text_token_price_long_context"]);
        if (input is null && output is null && cached is null)
            return null;
        return
        [
            new ModelPricingTier
            {
                Kind = "context",
                Threshold = threshold,
                InputPerMillion = input,
                OutputPerMillion = output,
                CacheReadPerMillion = cached
            }
        ];
    }

    private static HashSet<string>? Strings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(Text).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;

    // Prices are integers of USD cents per 100 million tokens: divide by 10,000 for USD per million.
    private static decimal? PerMillion(JsonNode? node) =>
        Number(node) is { } cents ? cents / 10_000m : null;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class XaiCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
