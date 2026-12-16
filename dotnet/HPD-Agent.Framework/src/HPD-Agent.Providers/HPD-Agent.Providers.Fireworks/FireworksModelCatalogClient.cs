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

namespace HPD.Agent.Providers.Fireworks;

/// <summary>
/// Fireworks AI's own model catalog, read from <c>/v1/accounts/fireworks/models</c>: the context length, tool and image
/// input support, and deprecation date it lists for each model.
/// </summary>
/// <remarks>
/// <para>
/// The route lies at the host root, not under the <c>/inference/v1</c> chat route, and pages with
/// <c>pageSize</c>/<c>pageToken</c>/<c>nextPageToken</c>. The list is read once, all pages, and kept for
/// <see cref="ListLifetime"/>. A model is named by its full resource name, <c>accounts/fireworks/models/x</c>, which is
/// also the id the chat route takes; the short name <c>x</c> finds it too. The list carries no prices and no output
/// limit, so neither is reported.
/// </para>
/// <para>Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source <c>fireworks</c>.</para>
/// </remarks>
internal sealed class FireworksModelCatalogClient(HttpClient http, Uri nativeRoot, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "fireworks";
    internal const string ModelPrefix = "accounts/fireworks/models/";
    internal const int PageSize = 200;
    internal static readonly TimeSpan ListLifetime = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (IReadOnlyDictionary<string, JsonNode> Models, DateTimeOffset ReadAt)? _list;

    /// <summary>The API root for a chat endpoint such as <c>https://api.fireworks.ai/inference/v1/</c>.</summary>
    internal static Uri NativeRoot(Uri endpoint) => new(Origin(endpoint, "/inference/v1", "/v1") + "/", UriKind.Absolute);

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
        if (models.TryGetValue(model.ModelName, out var entry) || models.TryGetValue(ModelPrefix + model.ModelName, out entry))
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
        var context = Number(entry["contextLength"]);
        var tools = Flag(entry["supportsTools"]);
        var image = Flag(entry["supportsImageInput"]);
        var deprecation = entry["deprecationDate"] as JsonObject;
        var deprecated = deprecation is not null && Number(deprecation["year"]) is not null;
        // Fireworks documents "deprecationDate" as the date the serverless deployment of the model is taken down.
        var shutdown = ShutdownDate(deprecation);
        var created = Text(entry["createTime"]) is { } stamp &&
            DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when)
            ? when.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = Text(entry["displayName"]) ?? key.ModelName,
            Limits = context is null ? null : new ModelLimits(context, null, null),
            Capabilities = tools is null && image is null
                ? null
                : new ModelCapabilities { Tools = tools, Attachments = image },
            Lifecycle = created is null && !deprecated
                ? null
                : new ModelLifecycle(null, created, deprecated ? "deprecated" : null, null, shutdown)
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
            string? pageToken = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                var path = "v1/accounts/fireworks/models?pageSize=" + PageSize.ToString(CultureInfo.InvariantCulture) +
                    (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken));
                using var response = await http.GetAsync(new Uri(nativeRoot, path), cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadFromJsonAsync(FireworksCatalogJsonContext.Default.JsonNode, cancellationToken)
                    .ConfigureAwait(false);
                if (body?["models"] is JsonArray data)
                    foreach (var entry in data.OfType<JsonNode>())
                        if (Text(entry["name"]) is { } id)
                            models[id] = entry;
                // A server that repeats a token would otherwise be read for ever.
                pageToken = Text(body?["nextPageToken"]) is { } next && seen.Add(next) ? next : null;
            }
            while (pageToken is not null);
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

    // A {year, month, day} date, kept only when it is a real calendar date.
    private static string? ShutdownDate(JsonObject? date) =>
        date is not null &&
        Number(date["year"]) is { } year && Number(date["month"]) is { } month && Number(date["day"]) is { } day &&
        year is >= 1 and <= 9999 && month is >= 1 and <= 12 && day is >= 1 and <= 31 &&
        DateOnly.TryParseExact($"{year:D4}-{month:D2}-{day:D2}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;

    private static bool? Flag(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
internal sealed partial class FireworksCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
