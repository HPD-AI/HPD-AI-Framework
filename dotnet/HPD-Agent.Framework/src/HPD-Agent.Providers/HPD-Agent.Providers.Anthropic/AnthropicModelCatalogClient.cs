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

namespace HPD.Agent.Providers.Anthropic;

/// <summary>
/// Anthropic's own model catalog: the Claude models the key can see, with the token limits, thinking and effort levels,
/// input kinds and lifecycle its <c>/v1/models</c> endpoint lists.
/// </summary>
/// <remarks>
/// <para>
/// The list is paged by cursor (<c>after_id</c>) and kept for <see cref="ListLifetime"/>. Anthropic states one input
/// limit (<c>max_input_tokens</c>) and no separate context window, so only <see cref="ModelLimits.InputTokens"/> and
/// <see cref="ModelLimits.OutputTokens"/> are set. The endpoint does not list tool use, so it is not reported, and it has
/// no prices.
/// </para>
/// <para>Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source <c>anthropic</c>.</para>
/// </remarks>
internal sealed class AnthropicModelCatalogClient(HttpClient http, Uri endpoint, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "anthropic";
    internal static readonly TimeSpan ListLifetime = TimeSpan.FromMinutes(10);
    private static readonly string[] EffortLevels = ["low", "medium", "high", "xhigh", "max"];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (IReadOnlyDictionary<string, JsonNode> Models, DateTimeOffset ReadAt)? _list;

    /// <summary>The address of the models route for an Anthropic API address, with or without a trailing <c>/v1</c>.</summary>
    internal static Uri ModelsUri(Uri endpoint, string? afterId = null)
    {
        var path = endpoint.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/v1".Length];
        var query = "?limit=1000" + (afterId is null ? "" : "&after_id=" + Uri.EscapeDataString(afterId));
        return new Uri(path + "/v1/models" + query);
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
            var descriptor = Describe(new ModelKey(SourceId, backendKey, id), entry);
            if (query.Matches(descriptor))
                yield return descriptor;
        }
    }

    internal ModelDescriptor Describe(ModelKey key, JsonNode entry)
    {
        var capabilities = entry["capabilities"] as JsonObject;
        var input = Number(entry["max_input_tokens"]);
        var output = Number(entry["max_tokens"]);
        var image = Supported(capabilities?["image_input"]);
        var pdf = Supported(capabilities?["pdf_input"]);
        var efforts = capabilities?["effort"] is JsonObject effort
            ? EffortLevels.Where(level => Supported(effort[level]) == true).ToArray()
            : null;
        var created = Text(entry["created_at"]) is { } createdAt &&
            DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) &&
            parsed.Year >= 2000
                ? parsed.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : null;
        var status = Text(entry["lifecycle"]);
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = Text(entry["display_name"]) ?? key.ModelName,
            Limits = input is null && output is null ? null : new ModelLimits(null, input, output),
            Capabilities = capabilities is null
                ? null
                : new ModelCapabilities
                {
                    Reasoning = Supported(capabilities["thinking"]),
                    ReasoningEfforts = efforts is { Length: > 0 } ? efforts : null,
                    StructuredOutput = Supported(capabilities["structured_outputs"]),
                    Attachments = image is null && pdf is null ? null : image == true || pdf == true,
                    InputModalities = ["text", .. (image == true ? ["image"] : Array.Empty<string>()),
                        .. (pdf == true ? ["pdf"] : Array.Empty<string>())]
                },
            Lifecycle = created is null && status is null ? null : new ModelLifecycle(null, created, status, null)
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
            var models = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            string? after = null;
            while (true)
            {
                using var response = await http.GetAsync(ModelsUri(endpoint, after), cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadFromJsonAsync(AnthropicCatalogJsonContext.Default.JsonNode, cancellationToken)
                    .ConfigureAwait(false);
                if (body?["data"] is JsonArray data)
                    foreach (var entry in data.OfType<JsonNode>())
                        if (Text(entry["id"]) is { } id)
                            models[id] = entry;
                var hasMore = body?["has_more"] is JsonValue more && more.TryGetValue<bool>(out var flag) && flag;
                var last = Text(body?["last_id"]);
                if (!hasMore || last is null || last == after)
                    break;
                after = last;
            }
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

    // A capability is an object with a "supported" flag.
    private static bool? Supported(JsonNode? node) =>
        node?["supported"] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class AnthropicCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
