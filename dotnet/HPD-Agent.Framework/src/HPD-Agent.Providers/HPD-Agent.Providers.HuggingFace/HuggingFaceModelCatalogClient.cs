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

namespace HPD.Agent.Providers.HuggingFace;

/// <summary>
/// The Hugging Face Inference Providers catalog: every chat model the router serves, as described by its
/// <c>/v1/models</c> list.
/// </summary>
/// <remarks>
/// <para>
/// A router model is served by several providers whose limits and prices differ, so one descriptor has to pick. The
/// policy is conservative, so that budgets and context checks hold whichever provider the router chooses:
/// </para>
/// <list type="bullet">
/// <item>Only providers whose <c>status</c> is <c>live</c> count; a model with no live provider is still returned, with
/// only its modalities.</item>
/// <item><see cref="ModelLimits.ContextWindow"/> is the smallest <c>context_length</c> and
/// <see cref="ModelLimits.OutputTokens"/> the smallest <c>max_completion_tokens</c> over the live providers.</item>
/// <item><see cref="ModelCapabilities.Tools"/> and <see cref="ModelCapabilities.StructuredOutput"/> are true only when
/// every live provider supports them.</item>
/// <item>Pricing (already USD per million tokens) is the most expensive live provider's, ranked by input plus output
/// price; a model none of whose live providers lists a price has none.</item>
/// <item>Reasoning comes from the model's own <c>reasoning</c> object; the effort <c>none</c> is not listed among the
/// supported efforts.</item>
/// </list>
/// <para>
/// A model name with a routing suffix (<c>:fastest</c>, <c>:cheapest</c>, <c>:&lt;provider&gt;</c>) is described by the
/// base id before the colon. The list is read once and kept for <see cref="ListLifetime"/>. Every value is labelled
/// <see cref="ModelFieldConfidence.Reported"/> with source <c>huggingface</c>.
/// </para>
/// </remarks>
internal sealed class HuggingFaceModelCatalogClient(HttpClient http, Uri endpoint, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "huggingface";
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
        var inputs = Strings(entry["architecture"]?["input_modalities"]);
        var outputs = Strings(entry["architecture"]?["output_modalities"]);
        var live = (entry["providers"] as JsonArray)?
            .OfType<JsonObject>()
            .Where(static provider => string.Equals(Text(provider["status"]), "live", StringComparison.OrdinalIgnoreCase))
            .ToList() ?? [];

        ModelCapabilities? capabilities;
        ModelLimits? limits = null;
        ModelPricing? pricing = null;
        ModelLifecycle? lifecycle = null;
        if (live.Count == 0)
        {
            capabilities = inputs is null && outputs is null
                ? null
                : new ModelCapabilities
                {
                    Attachments = inputs is null ? null : inputs.Contains("image") || inputs.Contains("file"),
                    InputModalities = inputs?.ToArray(),
                    OutputModalities = outputs?.ToArray()
                };
        }
        else
        {
            var context = live.Select(static provider => Number(provider["context_length"])).OfType<long>().DefaultIfEmpty().Min();
            var output = live.Select(static provider => Number(provider["max_completion_tokens"])).OfType<long>().DefaultIfEmpty().Min();
            limits = context == 0 && output == 0
                ? null
                : new ModelLimits(context == 0 ? null : context, null, output == 0 ? null : output);

            var reasoning = entry["reasoning"] as JsonObject;
            var efforts = Strings(reasoning?["supported_efforts"])?.Where(static e => !string.Equals(e, "none", StringComparison.OrdinalIgnoreCase)).ToArray();
            capabilities = new ModelCapabilities
            {
                Tools = live.All(static provider => Flag(provider["supports_tools"])),
                StructuredOutput = live.All(static provider => Flag(provider["supports_structured_output"])),
                Reasoning = reasoning is null ? null : true,
                ReasoningEfforts = efforts is { Length: > 0 } ? efforts : null,
                DefaultReasoningEffort = Text(reasoning?["default_effort"]),
                Attachments = inputs is null ? null : inputs.Contains("image") || inputs.Contains("file"),
                InputModalities = inputs?.ToArray(),
                OutputModalities = outputs?.ToArray()
            };

            var priced = live
                .Select(static provider => provider["pricing"] as JsonObject)
                .OfType<JsonObject>()
                .Where(static p => Price(p["input"]) is not null || Price(p["output"]) is not null)
                .OrderByDescending(static p => (Price(p["input"]) ?? 0m) + (Price(p["output"]) ?? 0m))
                .FirstOrDefault();
            if (priced is not null)
                pricing = new ModelPricing
                {
                    Currency = "USD",
                    InputPerMillion = Price(priced["input"]),
                    OutputPerMillion = Price(priced["output"]),
                    CacheReadPerMillion = Price(priced["input_cache_read"]),
                    CacheWritePerMillion = Price(priced["input_cache_write"])
                };

            if (Number(entry["created"]) is { } created)
                lifecycle = new ModelLifecycle(
                    null,
                    DateTimeOffset.FromUnixTimeSeconds(created).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    null,
                    null);
        }

        return new ModelDescriptor
        {
            Key = key,
            DisplayName = key.ModelName,
            Limits = limits,
            Capabilities = capabilities,
            Pricing = pricing,
            Lifecycle = lifecycle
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
            using var response = await http.GetAsync(new Uri(endpoint, "v1/models"), cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync(HuggingFaceCatalogJsonContext.Default.JsonNode, cancellationToken)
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

    private static HashSet<string>? Strings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(Text).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;

    private static bool Flag(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    // Prices are numbers of USD per million tokens.
    private static decimal? Price(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<decimal>(out var price) && price >= 0 ? price : null;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class HuggingFaceCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
