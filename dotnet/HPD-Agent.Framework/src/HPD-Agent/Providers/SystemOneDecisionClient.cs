#pragma warning disable MEAI001 // Decision clients are an experimental Microsoft.Extensions.AI contract.
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers;

/// <summary>
/// An <see cref="IDecisionClient"/> for the System One decisions protocol, <c>POST /v1/systemone</c>.
/// </summary>
/// <remarks>
/// <para>
/// System One is the wire format TypeSafe's Jev, OpenRouter, Ollama, DigitalOcean and self-hosted decision models
/// answer. One request carries a <c>state</c> (text or JSON), named questions and, where the backend takes them,
/// images; the response carries one answer per question, with probabilities.
/// </para>
/// <para>
/// The mapping to Microsoft.Extensions.AI:
/// <list type="bullet">
/// <item><see cref="BinaryDecisionQuestion"/> is a <c>noul</c> question; its true and false descriptions are its
/// <c>criteria</c>. Its answer's <c>noul</c> is <see cref="BinaryDecisionAnswer.TrueProbability"/>.</item>
/// <item><see cref="ChoiceDecisionQuestion"/> is a <c>choice</c> question, whose <c>criteria</c> map each candidate's
/// id to its description.</item>
/// <item><see cref="ScoreDecisionQuestion"/> is a <c>score</c> question, whose <c>criteria</c> list each level's
/// description in order. The protocol names levels by position, so the answer's probabilities are mapped back to
/// level ids.</item>
/// <item>A native <c>confidence</c> is in an answer's <see cref="DecisionAnswer.AdditionalProperties"/> under
/// <c>"confidence"</c>, and a score answer's <c>legend</c> under <c>"legend"</c>, keyed by level id.</item>
/// <item>A question the response does not answer, or answers with a <c>refusal</c>, is an
/// <see cref="UnansweredDecisionAnswer"/>; a refusal's <see cref="UnansweredDecisionAnswer.Reason"/> is
/// <see cref="DecisionUnansweredReason.Refusal"/>.</item>
/// <item>A choice or score distribution must give every option a probability and sum to one, within the rounding its
/// digits allow; a response that does not, or whose probabilities, confidences or token counts are out of range, is
/// an <see cref="InvalidOperationException"/>. Keys a backend adds to the body or an answer are ignored.</item>
/// <item>A response's <c>id</c>, <c>provider</c>, and its usage's <c>cost</c> and <c>is_byok</c> (OpenRouter sends
/// them) are in <see cref="DecisionResponse.AdditionalProperties"/> under those names.</item>
/// </list>
/// </para>
/// <para>
/// <see cref="DecisionRequest.State"/> and <see cref="DecisionRequest.Contents"/> together become one state, the state
/// first. Every question needs instructions, and descriptions are text only. Images (<see cref="DataContent"/>) are
/// sent as the backend takes them, chosen by <see cref="SystemOneMedia"/>:
/// <list type="bullet">
/// <item><see cref="SystemOneMedia.Assets"/> (TypeSafe, OpenRouter): each PNG or JPEG image is an <c>assets</c> entry
/// under a generated placeholder, and the placeholder stands in the state where the image stood among the
/// contents.</item>
/// <item><see cref="SystemOneMedia.Images"/> (Ollama): images, and WAV audio for audio models, are base64 entries
/// of <c>images</c>, shared by every question.</item>
/// <item><see cref="SystemOneMedia.None"/>: the request is text only, and media is refused.</item>
/// </list>
/// The protocol has no address form for media, so <see cref="UriContent"/> and <see cref="HostedFileContent"/> are
/// refused before anything is sent.
/// </para>
/// <para>
/// A <see cref="JsonObject"/> returned by <see cref="DecisionOptions.RawRepresentationFactory"/> is merged into the
/// request body, its properties replacing the client's, for fields this client does not model: Ollama's
/// <c>keep_alive</c>, OpenRouter's <c>provider</c>, <c>session_id</c>, <c>user</c> and <c>trace</c>.
/// </para>
/// <para>
/// The client does not own the <see cref="HttpClient"/>: authentication headers belong on it, and whoever created it
/// disposes it.
/// </para>
/// </remarks>
public sealed class SystemOneDecisionClient : IDecisionClient
{
    /// <summary>The key of a native confidence in <see cref="DecisionAnswer.AdditionalProperties"/>.</summary>
    public const string ConfidenceKey = "confidence";

    /// <summary>The key of a score answer's legend in <see cref="DecisionAnswer.AdditionalProperties"/>.</summary>
    public const string LegendKey = "legend";

    /// <summary>The key of a response's <c>id</c> in <see cref="DecisionResponse.AdditionalProperties"/>.</summary>
    public const string ResponseIdKey = "id";

    /// <summary>The key of the provider that answered, in <see cref="DecisionResponse.AdditionalProperties"/>.</summary>
    public const string ProviderKey = "provider";

    /// <summary>The key of the request's cost, as the backend reports it, in <see cref="DecisionResponse.AdditionalProperties"/>.</summary>
    public const string CostKey = "cost";

    /// <summary>The key of OpenRouter's bring-your-own-key flag in <see cref="DecisionResponse.AdditionalProperties"/>.</summary>
    public const string ByokKey = "is_byok";

    private const string Protocol = "the System One protocol";

    private static readonly DecisionKind[] SupportedKinds = [DecisionKind.Binary, DecisionKind.Choice, DecisionKind.Score];

    private readonly HttpClient _httpClient;
    private readonly Uri _requestUri;
    private readonly string? _defaultModelId;
    private readonly DecisionRequestLimits _limits;
    private readonly DecisionClientMetadata _metadata;
    private readonly DecisionWireReader _reader;
    private readonly SystemOneMedia _media;
    private readonly IReadOnlyDictionary<string, string>? _mediaHeaders;

    /// <summary>Creates a client for a System One endpoint.</summary>
    /// <param name="httpClient">The HTTP client to send with, carrying any authentication headers.</param>
    /// <param name="baseUri">
    /// The API's address, with or without a trailing <c>/v1</c>; requests go to <c>{baseUri}/v1/systemone</c>.
    /// </param>
    /// <param name="providerName">The name <see cref="DecisionClientMetadata.ProviderName"/> reports.</param>
    /// <param name="defaultModelId">The model asked when <see cref="DecisionOptions.ModelId"/> is not set.</param>
    /// <param name="limits">The backend's limits, checked before a request is sent.</param>
    /// <param name="media">How the backend takes images; <see cref="SystemOneMedia.None"/> refuses them.</param>
    /// <param name="mediaHeaders">Headers sent only with a request that carries media.</param>
    /// <param name="requestUri">
    /// The address requests go to, for a backend that serves the protocol elsewhere than <c>{baseUri}/v1/systemone</c>.
    /// </param>
    public SystemOneDecisionClient(
        HttpClient httpClient,
        Uri baseUri,
        string providerName = "system-one",
        string? defaultModelId = null,
        DecisionRequestLimits? limits = null,
        SystemOneMedia media = SystemOneMedia.None,
        IReadOnlyDictionary<string, string>? mediaHeaders = null,
        Uri? requestUri = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        if (!baseUri.IsAbsoluteUri)
            throw new ArgumentException("The System One address must be absolute.", nameof(baseUri));

        _httpClient = httpClient;
        if (requestUri is { IsAbsoluteUri: false })
            throw new ArgumentException("The System One request address must be absolute.", nameof(requestUri));
        _requestUri = requestUri ?? ResolveRequestUri(baseUri);
        _media = media;
        _mediaHeaders = mediaHeaders;
        _defaultModelId = string.IsNullOrWhiteSpace(defaultModelId) ? null : defaultModelId;
        _limits = limits ?? DecisionRequestLimits.None;
        _metadata = new DecisionClientMetadata(providerName, baseUri, _defaultModelId, SupportedKinds);
        _reader = new DecisionWireReader(providerName, roundedProbabilities: true);
    }

    /// <summary>The address requests are sent to.</summary>
    public Uri RequestUri => _requestUri;

    /// <summary>
    /// The <c>systemone</c> address for an API address: <c>{base}/systemone</c> when it ends in <c>/v1</c>, else
    /// <c>{base}/v1/systemone</c>.
    /// </summary>
    public static Uri ResolveRequestUri(Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        var text = baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        var path = text.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? "/systemone" : "/v1/systemone";
        return new Uri(text + path + baseUri.Query, UriKind.Absolute);
    }

    /// <inheritdoc />
    public async Task<DecisionResponse> GetDecisionAsync(
        DecisionRequest request,
        DecisionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var model = options?.ModelId ?? _defaultModelId
            ?? throw new InvalidOperationException(
                "A System One decision needs a model: set DecisionOptions.ModelId or the client's default model.");

        var (body, hasMedia) = CreateBody(request, options, model);
        using var message = new HttpRequestMessage(HttpMethod.Post, _requestUri)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (hasMedia && _mediaHeaders is not null)
            foreach (var (name, value) in _mediaHeaders)
                message.Headers.TryAddWithoutValidation(name, value);

        using var response = await _httpClient.SendAsync(message, cancellationToken).ConfigureAwait(false);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"The {_metadata.ProviderName} decisions API returned {(int)response.StatusCode} ({response.ReasonPhrase}): {payload}",
                inner: null,
                response.StatusCode);

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(payload);
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw _reader.Invalid("the response is not JSON", ex);
        }

        return ReadResponse(request, root);
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null)
            return null;
        if (serviceType == typeof(DecisionClientMetadata))
            return _metadata;
        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    /// <summary>Does nothing: the <see cref="HttpClient"/> belongs to whoever created it.</summary>
    public void Dispose()
    {
    }

    private (JsonObject Body, bool HasMedia) CreateBody(DecisionRequest request, DecisionOptions? options, string model)
    {
        _limits.Check(request);
        var questions = new JsonObject();
        foreach (var question in request.Questions)
            questions[question.Id] = WriteQuestion(question);

        var (state, assets, images) = WriteState(request);
        var body = new JsonObject
        {
            ["state"] = state,
            ["model"] = model,
            ["questions"] = questions
        };
        if (assets is not null)
            body["assets"] = assets;
        if (images is not null)
            body["images"] = images;

        if (options?.RawRepresentationFactory?.Invoke(this) is { } raw)
        {
            if (raw is not JsonObject overrides)
                throw new NotSupportedException(
                    $"A System One request can be extended only with a JsonObject, not '{raw.GetType().Name}'.");
            foreach (var (name, value) in overrides)
                body[name] = value?.DeepClone();
        }

        return (body, assets is not null || images is not null);
    }

    private (JsonNode State, JsonObject? Assets, JsonArray? Images) WriteState(DecisionRequest request)
    {
        var text = new StringBuilder();
        JsonObject? assets = null;
        JsonArray? images = null;

        void Append(string value)
        {
            if (string.IsNullOrEmpty(value))
                return;
            if (text.Length > 0)
                text.Append("\n\n");
            text.Append(value);
        }

        foreach (var content in request.Contents)
        {
            switch (content)
            {
                case TextContent textContent:
                    Append(textContent.Text);
                    break;
                case DataContent data when _media == SystemOneMedia.Assets:
                    var placeholder = Guid.NewGuid().ToString("D");
                    (assets ??= new JsonObject())[placeholder] = new JsonObject
                    {
                        ["type"] = "image",
                        ["format"] = AssetFormat(data.MediaType),
                        ["data_base64"] = Convert.ToBase64String(data.Data.Span)
                    };
                    Append(placeholder);
                    break;
                case DataContent data when _media == SystemOneMedia.Images:
                    if (!data.HasTopLevelMediaType("image") && !IsWav(data.MediaType))
                        throw new NotSupportedException(
                            $"Media of type '{data.MediaType}' is not supported by {Protocol} on this backend: it takes " +
                            "images, and WAV audio for audio models.");
                    (images ??= []).Add((JsonNode?)JsonValue.Create(Convert.ToBase64String(data.Data.Span)));
                    break;
                default:
                    throw new NotSupportedException(_media == SystemOneMedia.None || content is not (UriContent or HostedFileContent)
                        ? $"Content of type '{content.GetType().Name}' is not supported as decision input by {Protocol} on " +
                          "this backend" + (_media == SystemOneMedia.None ? ": it takes text only." : ".")
                        : $"{Protocol} takes media as data only, not as an address or a hosted file: send the bytes as DataContent.");
            }
        }

        if (request.State is not JsonElement state)
        {
            if (text.Length == 0)
                throw new ArgumentException("A decision request needs a state or content to decide about.", nameof(request));
            return (JsonValue.Create(text.ToString()), assets, images);
        }

        if (text.Length == 0)
            return (JsonNode.Parse(state.GetRawText())
                ?? throw new ArgumentException("A decision request's state cannot be JSON null.", nameof(request)), assets, images);

        // The protocol has one state: the state first, then the content, as one text.
        var stateText = state.ValueKind == JsonValueKind.String ? state.GetString()! : state.GetRawText();
        return (JsonValue.Create(stateText + "\n\n" + text), assets, images);
    }

    private static string AssetFormat(string mediaType) => mediaType.ToLowerInvariant() switch
    {
        "image/png" => "png",
        "image/jpeg" or "image/jpg" => "jpeg",
        _ => throw new NotSupportedException(
            $"Media of type '{mediaType}' is not supported by {Protocol} on this backend: it takes PNG and JPEG images.")
    };

    private static bool IsWav(string mediaType) =>
        mediaType.ToLowerInvariant() is "audio/wav" or "audio/x-wav" or "audio/wave" or "audio/vnd.wave";

    private static JsonObject WriteQuestion(DecisionQuestion question)
    {
        var instructions = DecisionWireReader.RequiredInstructions(question, Protocol);

        var wire = new JsonObject();
        switch (question)
        {
            case BinaryDecisionQuestion binary:
                wire["type"] = "noul";
                wire["instructions"] = instructions;
                var criteria = new JsonObject();
                if (binary.TrueDescription is { } whenTrue)
                    criteria["true"] = DecisionWireReader.Text(whenTrue, "decision descriptions", Protocol);
                if (binary.FalseDescription is { } whenFalse)
                    criteria["false"] = DecisionWireReader.Text(whenFalse, "decision descriptions", Protocol);
                if (criteria.Count > 0)
                    wire["criteria"] = criteria;
                break;
            case ChoiceDecisionQuestion choice:
                wire["type"] = "choice";
                wire["instructions"] = instructions;
                var candidates = new JsonObject();
                foreach (var candidate in choice.Candidates)
                    candidates[candidate.Id] = DecisionWireReader.Text(candidate.Description, "decision descriptions", Protocol);
                wire["criteria"] = candidates;
                break;
            case ScoreDecisionQuestion score:
                wire["type"] = "score";
                wire["instructions"] = instructions;
                var levels = new JsonArray();
                foreach (var level in score.Levels)
                    levels.Add((JsonNode?)JsonValue.Create(DecisionWireReader.Text(level.Description, "decision descriptions", Protocol)));
                wire["criteria"] = levels;
                break;
            default:
                throw new NotSupportedException(
                    $"Decision questions of type '{question.GetType().Name}' are not supported by the System One protocol.");
        }

        return wire;
    }

    private DecisionResponse ReadResponse(DecisionRequest request, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw _reader.Invalid("the response is not a JSON object");

        var answers = root.TryGetProperty("answers", out var answerObject) && answerObject.ValueKind == JsonValueKind.Object
            ? answerObject
            : throw _reader.Invalid("the response has no answers object");

        var result = new List<DecisionAnswer>(request.Questions.Count);
        foreach (var question in request.Questions)
            result.Add(_reader.Read(question, answers.TryGetProperty(question.Id, out var answer) ? answer : null));

        AdditionalPropertiesDictionary? properties = null;
        void Keep(string key, JsonElement value)
        {
            object? kept = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            };
            if (kept is not null)
                (properties ??= new())[key] = kept;
        }

        if (root.TryGetProperty("id", out var id))
            Keep(ResponseIdKey, id);
        if (root.TryGetProperty("provider", out var provider))
            Keep(ProviderKey, provider);
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("cost", out var cost))
                Keep(CostKey, cost);
            if (usage.TryGetProperty("is_byok", out var byok))
                Keep(ByokKey, byok);
        }

        return new DecisionResponse(result)
        {
            ModelId = root.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String
                ? model.GetString()
                : null,
            Usage = ReadUsage(root),
            AdditionalProperties = properties,
            RawRepresentation = root
        };
    }

    private UsageDetails? ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return null;
        var input = _reader.Tokens(usage, "input_tokens");
        var output = _reader.Tokens(usage, "output_tokens");
        var cached = usage.TryGetProperty("input_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object
            ? _reader.Tokens(details, "cached_tokens")
            : null;
        return new UsageDetails
        {
            InputTokenCount = input,
            OutputTokenCount = output,
            CachedInputTokenCount = cached,
            TotalTokenCount = input is null && output is null ? null : (input ?? 0) + (output ?? 0)
        };
    }
}

/// <summary>How a System One backend takes images.</summary>
public enum SystemOneMedia
{
    /// <summary>The backend takes text only; media is refused before a request is sent.</summary>
    None,

    /// <summary>
    /// TypeSafe's form, which OpenRouter also takes: PNG and JPEG images in <c>assets</c>, each under a placeholder that
    /// stands in the state where the image belongs.
    /// </summary>
    Assets,

    /// <summary>Ollama's form: base64 images, or WAV audio for audio models, in <c>images</c>, shared by every question.</summary>
    Images
}
