using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace HPD.Agent.Providers.DeepSeek;

/// <summary>
/// DeepSeek's own model catalog, read from <c>{endpoint}/models</c>: the context window, output cap, modalities and
/// reasoning-effort levels it lists for each model.
/// </summary>
/// <remarks>
/// <para>
/// The list is small, unpaged and read once, then kept for <see cref="ListLifetime"/>. <c>context_window</c> counts input
/// and output together. It carries no prices and no tool or structured-output flags, so none is reported.
/// </para>
/// <para>Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source <c>deepseek</c>.</para>
/// </remarks>
internal sealed class DeepSeekModelCatalogClient(HttpClient http, Uri endpoint, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "deepseek";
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
        var output = Number(entry["max_output_tokens"]);
        var inputs = Strings(entry["input_modalities"]);
        var outputs = Strings(entry["output_modalities"]);
        var efforts = Strings(entry["effort"]?["supported_levels"]);
        var defaultEffort = Text(entry["effort"]?["default_level"]);
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = Text(entry["name"]) ?? key.ModelName,
            Limits = context is null && output is null ? null : new ModelLimits(context, null, output),
            Capabilities = inputs is null && outputs is null && efforts is null && defaultEffort is null
                ? null
                : new ModelCapabilities
                {
                    InputModalities = inputs,
                    OutputModalities = outputs,
                    Reasoning = efforts is { Length: > 0 } || defaultEffort is not null ? true : null,
                    ReasoningEfforts = efforts,
                    DefaultReasoningEffort = defaultEffort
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
            var body = await response.Content.ReadFromJsonAsync(DeepSeekCatalogJsonContext.Default.JsonNode, cancellationToken)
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

    private static string[]? Strings(JsonNode? node) =>
        node is JsonArray array && array.Select(Text).OfType<string>().ToArray() is { Length: > 0 } values ? values : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class DeepSeekCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
