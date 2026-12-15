using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace HPD.Agent.Providers.OpenAI;

/// <summary>
/// The models an OpenAI API key may call, read from <c>/models</c>: each model's id, when it was created and, for a
/// model that is being retired, its shutdown date.
/// </summary>
/// <remarks>
/// <para>
/// The endpoint lists no context window, output limit, price or capability, so none is set: a missing limit stays
/// unknown and a fallback catalog such as models.dev keeps supplying it. The list is read once and kept for
/// <see cref="ListLifetime"/>.
/// </para>
/// <para>
/// The contracts' <see cref="ModelLifecycle"/> has no shutdown field, and the lifecycle is resolved as one value, so
/// it is set only for a model that states a <c>shutdown_date</c>: <see cref="ModelLifecycle.Status"/> is
/// <c>shutdown:YYYY-MM-DD</c> and <see cref="ModelLifecycle.ReleaseDate"/> is the <c>created</c> date. Every other
/// model leaves the lifecycle unknown so a fallback catalog's family and release date are kept.
/// </para>
/// <para>Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source <c>openai</c>.</para>
/// </remarks>
internal sealed class OpenAIModelCatalogClient(HttpClient http, Uri endpoint, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "openai";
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
        var shutdown = ShutdownDate(entry["shutdown_date"]);
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = key.ModelName,
            Lifecycle = shutdown is null ? null : new ModelLifecycle(null, ReleaseDate(entry["created"]), "shutdown:" + shutdown, null)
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
            var body = await response.Content.ReadFromJsonAsync(OpenAICatalogJsonContext.Default.JsonNode, cancellationToken)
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

    // "created" is unix seconds.
    private static string? ReleaseDate(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var seconds) && seconds > 0 &&
        seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() / 2
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

    // "shutdown_date" is "YYYY-MM-DD"; anything else is not trusted.
    private static string? ShutdownDate(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) &&
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class OpenAICatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
