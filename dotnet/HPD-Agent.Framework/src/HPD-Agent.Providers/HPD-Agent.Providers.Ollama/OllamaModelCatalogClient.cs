using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent.Providers.Ollama;

/// <summary>
/// The model catalog of one Ollama server: the models it has pulled, with the details it reports for them.
/// </summary>
/// <remarks>
/// <para>
/// The context window is the one the server works with, because Ollama silently drops the start of a prompt
/// longer than that: the context of the model as loaded (<c>/api/ps</c>), else the <c>num_ctx</c> its Modelfile
/// sets (<c>/api/show</c>), else the context length the model was trained with. A <c>num_ctx</c> a request sets
/// itself is not reflected.
/// </para>
/// <para>Every value is labelled <see cref="ModelFieldConfidence.Reported"/> with source <c>ollama</c>.</para>
/// </remarks>
internal sealed class OllamaModelCatalogClient(HttpClient http, Uri endpoint, string backendKey, TimeProvider time)
    : IModelCatalogClient
{
    internal const string SourceId = "ollama";

    public async ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!string.Equals(model.ProviderKey, SourceId, StringComparison.OrdinalIgnoreCase))
            return null;
        var show = await ShowAsync(model.ModelName, cancellationToken).ConfigureAwait(false);
        if (show is null)
            return null;
        var loaded = await LoadedContextAsync(cancellationToken).ConfigureAwait(false);
        return Describe(model, show, Loaded(loaded, model.ModelName));
    }

    public async IAsyncEnumerable<ModelDescriptor> ListModelsAsync(
        ModelQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.ProviderKey is not null && !string.Equals(query.ProviderKey, SourceId, StringComparison.OrdinalIgnoreCase) ||
            query.BackendKey is not null && !string.Equals(query.BackendKey, backendKey, StringComparison.OrdinalIgnoreCase))
            yield break;
        var tags = await GetJsonAsync("api/tags", cancellationToken).ConfigureAwait(false);
        var loaded = await LoadedContextAsync(cancellationToken).ConfigureAwait(false);
        foreach (var name in Names(tags?["models"]))
        {
            var key = new ModelKey(SourceId, backendKey, name);
            if (!string.IsNullOrEmpty(query.Search) && !name.Contains(query.Search, StringComparison.OrdinalIgnoreCase))
                continue;
            var show = await ShowAsync(name, cancellationToken).ConfigureAwait(false);
            var descriptor = show is null
                ? new ModelDescriptor { Key = key, DisplayName = name }.Attribute(SourceId, ModelFieldConfidence.Reported, time.GetUtcNow())
                : Describe(key, show, Loaded(loaded, name));
            if (query.Matches(descriptor))
                yield return descriptor;
        }
    }

    internal ModelDescriptor Describe(ModelKey key, JsonNode show, long? loadedContext)
    {
        var info = show["model_info"] as JsonObject;
        var architecture = info?["general.architecture"]?.GetValue<string>();
        long? trained = architecture is null ? null : Number(info?[$"{architecture}.context_length"]);
        var context = loadedContext ?? Parameter(show["parameters"]?.GetValue<string>(), "num_ctx") ?? trained;
        var capabilities = show["capabilities"] is JsonArray array
            ? array.Select(static item => item?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        return new ModelDescriptor
        {
            Key = key,
            DisplayName = key.ModelName,
            Limits = context is null ? null : new ModelLimits(context, null, null),
            Capabilities = capabilities is null
                ? null
                : new ModelCapabilities
                {
                    Tools = capabilities.Contains("tools"),
                    Reasoning = capabilities.Contains("thinking"),
                    InputModalities = capabilities.Contains("vision") ? ["text", "image"] : ["text"],
                    OutputModalities = capabilities.Contains("embedding") ? ["embedding"] : ["text"]
                },
            Lifecycle = show["details"]?["family"]?.GetValue<string>() is { } family
                ? new ModelLifecycle(family, null, null, true)
                : null
        }.Attribute(SourceId, ModelFieldConfidence.Reported, time.GetUtcNow());
    }

    private async ValueTask<JsonNode?> ShowAsync(string model, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync(
            new Uri(endpoint, "api/show"),
            new JsonObject { ["model"] = model },
            OllamaCatalogJsonContext.Default.JsonObject,
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync(OllamaCatalogJsonContext.Default.JsonNode, cancellationToken)
            .ConfigureAwait(false);
    }

    // Older servers do not report a loaded model's context; then nothing is known from /api/ps.
    private async ValueTask<Dictionary<string, long>> LoadedContextAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        JsonNode? running;
        try
        {
            running = await GetJsonAsync("api/ps", cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return result;
        }
        if (running?["models"] is JsonArray models)
            foreach (var model in models)
                if (model?["name"]?.GetValue<string>() is { } name && Number(model["context_length"]) is { } context)
                    result[name] = context;
        return result;
    }

    private async ValueTask<JsonNode?> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri(endpoint, path), cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync(OllamaCatalogJsonContext.Default.JsonNode, cancellationToken)
            .ConfigureAwait(false);
    }

    private static long? Loaded(Dictionary<string, long> loaded, string name) =>
        loaded.TryGetValue(name, out var context) ? context : null;

    private static IEnumerable<string> Names(JsonNode? models) =>
        models is JsonArray array
            ? array.Select(static model => (model?["name"] ?? model?["model"])?.GetValue<string>())
                .OfType<string>()
                .Order(StringComparer.Ordinal)
            : [];

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) && number > 0 ? number : null;

    /// <summary>Reads one numeric Modelfile parameter from <c>/api/show</c>'s <c>parameters</c> text.</summary>
    internal static long? Parameter(string? parameters, string name)
    {
        if (string.IsNullOrEmpty(parameters))
            return null;
        foreach (var line in parameters.Split('\n'))
        {
            var parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[0] == name &&
                long.TryParse(parts[1].Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) &&
                value > 0)
                return value;
        }
        return null;
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonNode))]
[System.Text.Json.Serialization.JsonSerializable(typeof(JsonObject))]
internal sealed partial class OllamaCatalogJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
