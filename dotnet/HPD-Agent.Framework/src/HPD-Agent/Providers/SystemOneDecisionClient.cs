#pragma warning disable MEAI001 // Decision clients are an experimental Microsoft.Extensions.AI contract.
using System.Globalization;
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
/// System One is the wire format TypeSafe's Jev, OpenRouter's decisions endpoint, Ollama and self-hosted decision
/// models (such as CLM and Laya) answer. One request carries a <c>state</c> (text or JSON) and named questions; the
/// response carries one answer per question, with probabilities.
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
/// </list>
/// </para>
/// <para>
/// The protocol takes text only, and requires instructions on every question. A request with image content, or a
/// question without instructions, is refused before anything is sent. <see cref="DecisionRequest.State"/> and
/// <see cref="DecisionRequest.Contents"/> together become one textual state, the state first.
/// </para>
/// <para>
/// A <c>"temperature"</c> in <see cref="DecisionOptions.AdditionalProperties"/> is sent as the request's temperature.
/// A <see cref="JsonObject"/> returned by <see cref="DecisionOptions.RawRepresentationFactory"/> is merged into the
/// request body, its properties replacing the client's, for fields this client does not model.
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

    /// <summary>The key of the request temperature in <see cref="DecisionOptions.AdditionalProperties"/>.</summary>
    public const string TemperatureKey = "temperature";

    private const string Protocol = "the System One protocol";

    private static readonly DecisionKind[] SupportedKinds = [DecisionKind.Binary, DecisionKind.Choice, DecisionKind.Score];

    private readonly HttpClient _httpClient;
    private readonly Uri _requestUri;
    private readonly string? _defaultModelId;
    private readonly DecisionRequestLimits _limits;
    private readonly DecisionClientMetadata _metadata;
    private readonly DecisionWireReader _reader;

    /// <summary>Creates a client for a System One endpoint.</summary>
    /// <param name="httpClient">The HTTP client to send with, carrying any authentication headers.</param>
    /// <param name="baseUri">
    /// The API's address, with or without a trailing <c>/v1</c>; requests go to <c>{baseUri}/v1/systemone</c>.
    /// </param>
    /// <param name="providerName">The name <see cref="DecisionClientMetadata.ProviderName"/> reports.</param>
    /// <param name="defaultModelId">The model asked when <see cref="DecisionOptions.ModelId"/> is not set.</param>
    /// <param name="limits">The backend's limits, checked before a request is sent.</param>
    public SystemOneDecisionClient(
        HttpClient httpClient,
        Uri baseUri,
        string providerName = "system-one",
        string? defaultModelId = null,
        DecisionRequestLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        if (!baseUri.IsAbsoluteUri)
            throw new ArgumentException("The System One address must be absolute.", nameof(baseUri));

        _httpClient = httpClient;
        _requestUri = ResolveRequestUri(baseUri);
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

        var body = CreateBody(request, options, model);
        using var message = new HttpRequestMessage(HttpMethod.Post, _requestUri)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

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

    private JsonObject CreateBody(DecisionRequest request, DecisionOptions? options, string model)
    {
        _limits.Check(request);
        var questions = new JsonObject();
        foreach (var question in request.Questions)
            questions[question.Id] = WriteQuestion(question);

        var body = new JsonObject
        {
            ["state"] = WriteState(request),
            ["model"] = model,
            ["questions"] = questions
        };
        if (options?.AdditionalProperties is { } properties &&
            properties.TryGetValue(TemperatureKey, out var temperature) && temperature is not null)
            body["temperature"] = ReadTemperature(temperature);

        if (options?.RawRepresentationFactory?.Invoke(this) is { } raw)
        {
            if (raw is not JsonObject overrides)
                throw new NotSupportedException(
                    $"A System One request can be extended only with a JsonObject, not '{raw.GetType().Name}'.");
            foreach (var (name, value) in overrides)
                body[name] = value?.DeepClone();
        }

        return body;
    }

    private static JsonNode WriteState(DecisionRequest request)
    {
        var text = DecisionWireReader.Text(request.Contents, "decision input", Protocol);
        if (request.State is not JsonElement state)
        {
            if (text.Length == 0)
                throw new ArgumentException("A decision request needs a state or content to decide about.", nameof(request));
            return JsonValue.Create(text);
        }

        if (text.Length == 0)
            return JsonNode.Parse(state.GetRawText())
                ?? throw new ArgumentException("A decision request's state cannot be JSON null.", nameof(request));

        // The protocol has one state: the state first, then the content, as one text.
        var stateText = state.ValueKind == JsonValueKind.String ? state.GetString()! : state.GetRawText();
        return JsonValue.Create(stateText + "\n\n" + text);
    }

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

    private static double ReadTemperature(object value) => value switch
    {
        double number => number,
        float number => number,
        decimal number => (double)number,
        int number => number,
        long number => number,
        JsonElement { ValueKind: JsonValueKind.Number } element => element.GetDouble(),
        string text when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => throw new ArgumentException($"The decision temperature must be a number, not '{value}'.", nameof(value))
    };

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

        return new DecisionResponse(result)
        {
            ModelId = root.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String
                ? model.GetString()
                : null,
            Usage = ReadUsage(root),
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
