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

namespace HPD.Agent.Providers.Mistral;

/// <summary>
/// Mistral's own model catalog: the models the key can use, with the context length, capability flags and deprecation
/// its <c>/v1/models</c> endpoint lists.
/// </summary>
/// <remarks>
/// <para>
/// The endpoint returns the whole list at once, which is kept for <see cref="ListLifetime"/>. An alias such as
/// <c>mistral-large-latest</c> names the same model as its card, so a lookup matches an id or any alias. Fine-tuned
/// models are left out of the list. Mistral states no output cap, no prices and no structured-output flag, so none are
/// reported.
/// </para>
/// <para>Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source <c>mistral</c>.</para>
/// </remarks>
internal sealed class MistralModelCatalogClient(HttpClient http, Uri endpoint, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "mistral";
    internal static readonly TimeSpan ListLifetime = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (IReadOnlyList<JsonNode> Models, IReadOnlyDictionary<string, JsonNode> ByName, DateTimeOffset ReadAt)? _list;

    /// <summary>The address of the models route for a Mistral API address, with or without a trailing <c>/v1</c>.</summary>
    internal static Uri ModelsUri(Uri endpoint)
    {
        var path = endpoint.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/v1".Length];
        return new Uri(path + "/v1/models");
    }

    public async ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!string.Equals(model.ProviderKey, SourceId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(model.BackendKey, backendKey, StringComparison.OrdinalIgnoreCase))
            return null;
        var (_, byName) = await ReadModelsAsync(cancellationToken).ConfigureAwait(false);
        return byName.TryGetValue(model.ModelName, out var entry) ? Describe(model, entry) : null;
    }

    public async IAsyncEnumerable<ModelDescriptor> ListModelsAsync(
        ModelQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.ProviderKey is not null && !string.Equals(query.ProviderKey, SourceId, StringComparison.OrdinalIgnoreCase) ||
            query.BackendKey is not null && !string.Equals(query.BackendKey, backendKey, StringComparison.OrdinalIgnoreCase))
            yield break;
        var (models, _) = await ReadModelsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var entry in models.OrderBy(static entry => Text(entry["id"]), StringComparer.Ordinal))
        {
            if (string.Equals(Text(entry["type"] ?? entry["TYPE"]), "fine-tuned", StringComparison.OrdinalIgnoreCase))
                continue;
            var descriptor = Describe(new ModelKey(SourceId, backendKey, Text(entry["id"])!), entry);
            if (query.Matches(descriptor))
                yield return descriptor;
        }
    }

    internal ModelDescriptor Describe(ModelKey key, JsonNode entry)
    {
        var capabilities = entry["capabilities"] as JsonObject;
        var context = Number(entry["max_context_length"]);
        var released = Text(entry["released_at"]) is { Length: >= 10 } date && DateOnly.TryParse(date[..10], out _) ? date[..10] : null;
        var created = released is null ? Number(entry["created"]) : null;
        var deprecated = entry["deprecation"] is { } deprecation && deprecation.GetValueKind() != System.Text.Json.JsonValueKind.Null;
        var embeddingOnly = Flag(capabilities, "embedding") == true && Flag(capabilities, "completion_chat") != true;
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = Text(entry["name"]) ?? Text(entry["id"]) ?? key.ModelName,
            Limits = context is null ? null : new ModelLimits(context, null, null),
            Capabilities = capabilities is null
                ? null
                : new ModelCapabilities
                {
                    Tools = Flag(capabilities, "function_calling"),
                    Reasoning = Flag(capabilities, "reasoning"),
                    InputModalities = ["text", .. (Flag(capabilities, "vision") == true ? ["image"] : Array.Empty<string>()),
                        .. (Flag(capabilities, "audio") == true ? ["audio"] : Array.Empty<string>())],
                    OutputModalities = embeddingOnly ? ["embedding"] : null
                },
            Lifecycle = created is null && released is null && !deprecated
                ? null
                : new ModelLifecycle(
                    null,
                    released ?? (created is null
                        ? null
                        : DateTimeOffset.FromUnixTimeSeconds(created.Value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    deprecated ? "deprecated" : null,
                    null)
        }.Attribute(SourceId, ModelFieldConfidence.Reported, time.GetUtcNow());
    }

    private async ValueTask<(IReadOnlyList<JsonNode> Models, IReadOnlyDictionary<string, JsonNode> ByName)> ReadModelsAsync(
        CancellationToken cancellationToken)
    {
        if (_list is { } fresh && time.GetUtcNow() - fresh.ReadAt < ListLifetime)
            return (fresh.Models, fresh.ByName);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_list is { } current && time.GetUtcNow() - current.ReadAt < ListLifetime)
                return (current.Models, current.ByName);
            using var response = await http.GetAsync(ModelsUri(endpoint), cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync(MistralCatalogJsonContext.Default.JsonNode, cancellationToken)
                .ConfigureAwait(false);
            var models = new List<JsonNode>();
            var byName = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            if (body?["data"] is JsonArray data)
                foreach (var entry in data.OfType<JsonNode>())
                    if (Text(entry["id"]) is { } id)
                    {
                        models.Add(entry);
                        byName[id] = entry;
                    }
            // An alias never hides a model's own id.
            foreach (var entry in models)
                if (entry["aliases"] is JsonArray aliases)
                    foreach (var alias in aliases.Select(Text).OfType<string>())
                        byName.TryAdd(alias, entry);
            _list = (models, byName, time.GetUtcNow());
            return (models, byName);
        }
        catch (HttpRequestException) when (_list is not null)
        {
            // The host is unreachable: keep describing from the list already read, and try again in a minute
            // instead of failing every caller until it is back.
            var stale = _list.Value;
            _list = (stale.Models, stale.ByName, time.GetUtcNow() - ListLifetime + TimeSpan.FromMinutes(1));
            return (stale.Models, stale.ByName);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool? Flag(JsonObject? capabilities, string name) =>
        capabilities?[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class MistralCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
