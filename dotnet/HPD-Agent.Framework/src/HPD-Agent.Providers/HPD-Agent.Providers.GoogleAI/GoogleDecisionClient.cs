#pragma warning disable MEAI001 // Decision clients are an experimental Microsoft.Extensions.AI contract.
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using GenerativeAI;
using GenerativeAI.Clients;
using GenerativeAI.Core;
using GenerativeAI.Exceptions;
using GenerativeAI.Types;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using GoogleChoiceQuestion = GenerativeAI.Types.ChoiceDecisionQuestion;
using GoogleQuestion = GenerativeAI.Types.DecisionQuestion;
using GoogleScoreQuestion = GenerativeAI.Types.ScoreDecisionQuestion;
using MeaiAnswer = Microsoft.Extensions.AI.DecisionAnswer;
using MeaiChoiceQuestion = Microsoft.Extensions.AI.ChoiceDecisionQuestion;
using MeaiQuestion = Microsoft.Extensions.AI.DecisionQuestion;
using MeaiScoreQuestion = Microsoft.Extensions.AI.ScoreDecisionQuestion;

namespace HPD.Agent.Providers.GoogleAI;

/// <summary>
/// An <see cref="IDecisionClient"/> for the Gemini Decisions API, <c>POST {apiVersion}/decisions</c>, sent through the
/// Google_GenerativeAI SDK's <see cref="DecisionsClient"/>.
/// </summary>
/// <remarks>
/// <para>
/// The endpoint answers yes/no, choice and score questions about text and media with unrounded probabilities. The SDK
/// carries the request and response; this client maps them to and from Microsoft.Extensions.AI and checks them:
/// <list type="bullet">
/// <item>The input is text, or text and media blocks when the request has media. <see cref="DecisionRequest.State"/>
/// comes first, as text, then <see cref="DecisionRequest.Contents"/> in order. Images, audio, video and documents
/// (PDF and office files) may be data (<see cref="DataContent"/>), an HTTPS or YouTube address
/// (<see cref="UriContent"/>), or a Files API file (<see cref="HostedFileContent"/>, its id <c>files/…</c> or its
/// address). The endpoint does not take <c>gs://</c> addresses.</item>
/// <item>Question ids may hold only letters, digits, <c>_</c> and <c>-</c>, so each question is sent as <c>q0</c>,
/// <c>q1</c>, … and its answer read back by that id. The ids are not shown to the model.</item>
/// <item>A medium's <c>"resolution"</c> in its <see cref="AIContent.AdditionalProperties"/> (<c>low</c>,
/// <c>medium</c>, <c>high</c>, or <c>ultra_high</c> for images) is sent with images, video and documents.</item>
/// </list>
/// </para>
/// <para>
/// Instructions, candidate and level descriptions are text only, and every question needs instructions. The
/// endpoint's limits are checked before a request is sent: 1000 questions; 2 to 255 candidates and 2 to 255 levels;
/// candidate ids of at most 128 characters, with no control characters and no leading or trailing whitespace.
/// Probabilities must sum to one within float error, every candidate must have one, and each answer must match its
/// question's kind; the SDK does not check these.
/// </para>
/// <para>
/// When the endpoint's safety filters block the input, whether as <c>prompt_feedback.block_reason</c> or as a 400
/// error with a safety code, every question is <see cref="UnansweredDecisionAnswer"/> with <see cref="InputBlocked"/>,
/// and the reason and its message are in the answer's <see cref="AIContent.AdditionalProperties"/> as
/// <c>block_reason</c> and <c>block_reason_message</c>. Any other error is an <see cref="HttpRequestException"/> with
/// the status code, its inner exception the SDK's <see cref="ApiException"/> when the body was a Google error.
/// </para>
/// <para>
/// The response names no model, so <see cref="DecisionResponse.ModelId"/> is the model asked, and
/// <see cref="DecisionResponse.RawRepresentation"/> is the SDK's <see cref="CreateDecisionResponse"/>. Input tokens per
/// modality are in <see cref="UsageDetails.AdditionalCounts"/> as <c>text_prompt_tokens</c>, <c>image_prompt_tokens</c>
/// and so on, and cached tokens per modality as <c>text_cached_tokens</c> and so on.
/// </para>
/// </remarks>
public sealed class GoogleDecisionClient : IDecisionClient
{
    /// <summary>The Gemini API's address.</summary>
    public static Uri DefaultEndpoint { get; } = new("https://generativelanguage.googleapis.com");

    /// <summary>The key of a medium's resolution in its <see cref="AIContent.AdditionalProperties"/>.</summary>
    public const string ResolutionKey = "resolution";

    /// <summary>The reason every question is unanswered when the endpoint's safety filters block the input.</summary>
    public static DecisionUnansweredReason InputBlocked { get; } = new("input_blocked");

    /// <summary>The key of the block reason (<c>safety</c>, <c>prohibited_content</c>, …) on a blocked answer.</summary>
    public const string BlockReasonKey = "block_reason";

    /// <summary>The key of the endpoint's message on a blocked answer.</summary>
    public const string BlockReasonMessageKey = "block_reason_message";

    /// <summary>The endpoint's limits.</summary>
    public static DecisionRequestLimits Limits { get; } = new(
        MaxQuestions: 1000, MaxChoiceCandidates: 255, MaxScoreLevels: 255, MaxCandidateIdLength: 128);

    private const string Protocol = "the Gemini Decisions API";
    private static readonly DecisionKind[] SupportedKinds = [DecisionKind.Binary, DecisionKind.Choice, DecisionKind.Score];

    private readonly HttpClient _transport;
    private readonly HttpClient? _ownedInner;
    private readonly DecisionsClient _decisions;
    private readonly string _baseUrl;
    private readonly string? _defaultModelId;
    private readonly DecisionClientMetadata _metadata;
    private readonly DecisionWireReader _reader;

    /// <summary>Creates a client for the Gemini Decisions API with an API key.</summary>
    /// <param name="apiKey">The Gemini API key.</param>
    /// <param name="defaultModelId">The model asked when <see cref="DecisionOptions.ModelId"/> is not set.</param>
    /// <param name="apiVersion">The API version, <c>v1beta</c> when not set.</param>
    public GoogleDecisionClient(string apiKey, string? defaultModelId = null, string? apiVersion = null)
        : this(new GoogleAIPlatformAdapter(apiKey, string.IsNullOrWhiteSpace(apiVersion) ? ApiVersions.v1Beta : apiVersion),
            defaultModelId: defaultModelId)
    {
    }

    /// <summary>Creates a client for the Gemini Decisions API on an SDK platform adapter.</summary>
    /// <param name="platform">The adapter that authorizes requests and names the API version.</param>
    /// <param name="httpClient">
    /// The HTTP client to send with, which the client does not dispose; a new one when not set. Headers on it are sent
    /// with every request.
    /// </param>
    /// <param name="defaultModelId">The model asked when <see cref="DecisionOptions.ModelId"/> is not set.</param>
    /// <param name="endpoint">The API's address, for a proxy; <see cref="DefaultEndpoint"/> when not set.</param>
    /// <param name="providerName">The name <see cref="DecisionClientMetadata.ProviderName"/> reports.</param>
    /// <param name="logger">The SDK's logger.</param>
    public GoogleDecisionClient(
        IPlatformAdapter platform,
        HttpClient? httpClient = null,
        string? defaultModelId = null,
        Uri? endpoint = null,
        string providerName = "google-ai",
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        if (endpoint is { IsAbsoluteUri: false })
            throw new ArgumentException("The Gemini API address must be absolute.", nameof(endpoint));

        if (httpClient is null)
            _ownedInner = httpClient = new HttpClient();
        _transport = new HttpClient(new DecisionsTransport(httpClient, endpoint), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _decisions = new DecisionsClient(platform, _transport, logger!);
        _baseUrl = (endpoint?.GetLeftPart(UriPartial.Path).TrimEnd('/') ?? DefaultEndpoint.GetLeftPart(UriPartial.Authority)) +
            "/" + new Uri(platform.GetBaseUrl()).AbsolutePath.Trim('/') + "/";
        _defaultModelId = string.IsNullOrWhiteSpace(defaultModelId) ? null : defaultModelId;
        _metadata = new DecisionClientMetadata(providerName, endpoint ?? DefaultEndpoint, _defaultModelId, SupportedKinds);
        _reader = new DecisionWireReader(providerName, roundedProbabilities: false);
    }

    /// <summary>The address requests are sent to.</summary>
    public Uri RequestUri => new(_baseUrl + "decisions");

    /// <inheritdoc />
    public async Task<DecisionResponse> GetDecisionAsync(
        DecisionRequest request,
        DecisionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var model = options?.ModelId ?? _defaultModelId
            ?? throw new InvalidOperationException(
                "A Gemini decision needs a model: set DecisionOptions.ModelId or the client's default model.");
        Limits.Check(request);
        CheckQuestions(request);

        var wire = new CreateDecisionRequest
        {
            Model = model,
            Input = WriteInput(request),
            Questions = new Dictionary<string, GoogleQuestion>()
        };
        for (var index = 0; index < request.Questions.Count; index++)
            wire.Questions[WireId(index)] = WriteQuestion(request.Questions[index]);
        if (options?.RawRepresentationFactory?.Invoke(this) is { } raw)
            Extend(wire, raw);

        CreateDecisionResponse response;
        try
        {
            response = await _decisions.CreateAsync(wire, cancellationToken).ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            throw new HttpRequestException(
                $"The {_metadata.ProviderName} decisions API returned {ex.ErrorCode}" +
                (string.IsNullOrEmpty(ex.ErrorStatus) || ex.ErrorStatus == "Unknown status" ? "" : $" ({ex.ErrorStatus})") +
                $": {ex.ErrorMessage}",
                ex,
                (HttpStatusCode)ex.ErrorCode);
        }
        catch (JsonException ex)
        {
            throw _reader.Invalid("the response is not JSON", ex);
        }

        return ReadResponse(request, response, model);
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null)
            return null;
        if (serviceType == typeof(DecisionClientMetadata))
            return _metadata;
        if (serviceType == typeof(DecisionsClient))
            return _decisions;
        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    /// <summary>Releases the client's own transport; an <see cref="HttpClient"/> passed in stays open.</summary>
    public void Dispose()
    {
        _transport.Dispose();
        _ownedInner?.Dispose();
    }

    private static string WireId(int index) => "q" + index.ToString(CultureInfo.InvariantCulture);

    private static void Extend(CreateDecisionRequest wire, object raw)
    {
        if (raw is CreateDecisionRequest)
            throw new NotSupportedException(
                "A Gemini decision request cannot be replaced: each answer is read back by the id its question was sent under. " +
                "Return a JsonObject of extra body fields instead.");
        if (raw is not System.Text.Json.Nodes.JsonObject overrides)
            throw new NotSupportedException(
                $"A Gemini decision request can be extended only with a JsonObject, not '{raw.GetType().Name}'.");
        foreach (var (name, value) in overrides)
        {
            if (string.Equals(name.Replace("_", "", StringComparison.Ordinal), "questions", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException(
                    "A Gemini decision request's questions cannot be replaced: each answer is read back by the id its question was sent under.");
            using var document = JsonDocument.Parse(value?.ToJsonString() ?? "null");
            (wire.ExtensionData ??= new())[name] = document.RootElement.Clone();
        }
    }

    private InteractionInput WriteInput(DecisionRequest request)
    {
        var blocks = new List<InteractionContent>();
        var hasMedia = false;
        var text = new StringBuilder();

        void FlushText()
        {
            if (text.Length == 0)
                return;
            blocks.Add(new InteractionTextContent { Text = text.ToString() });
            text.Clear();
        }

        void AppendText(string value)
        {
            if (string.IsNullOrEmpty(value))
                return;
            if (text.Length > 0)
                text.Append("\n\n");
            text.Append(value);
        }

        if (request.State is JsonElement state)
            AppendText(state.ValueKind == JsonValueKind.String ? state.GetString()! : state.GetRawText());

        foreach (var content in request.Contents)
        {
            if (content is TextContent textContent)
            {
                AppendText(textContent.Text);
                continue;
            }

            FlushText();
            hasMedia = true;
            blocks.Add(WriteMedia(content));
        }

        if (!hasMedia)
        {
            return text.Length > 0
                ? InteractionInput.FromText(text.ToString())
                : throw new ArgumentException("A decision request needs a state or content to decide about.", nameof(request));
        }

        FlushText();
        return InteractionInput.FromContents(blocks);
    }

    private InteractionMediaContent WriteMedia(AIContent content)
    {
        var (mediaType, data, uri) = content switch
        {
            DataContent dataContent => (dataContent.MediaType, Convert.ToBase64String(dataContent.Data.Span), (string?)null),
            UriContent uriContent => (uriContent.MediaType, (string?)null, MediaUri(uriContent.Uri)),
            HostedFileContent file => (file.MediaType, (string?)null, FileUri(file.FileId)),
            _ => throw new NotSupportedException(
                $"Content of type '{content.GetType().Name}' is not supported as decision input by {Protocol}: " +
                "it takes text, and images, audio, video and documents as data, addresses or Files API files.")
        };
        if (string.IsNullOrWhiteSpace(mediaType))
            throw new ArgumentException(
                $"Decision input of type '{content.GetType().Name}' needs a media type for {Protocol}.", nameof(content));

        var kind = Kind(mediaType);
        var resolution = Resolution(content, kind);
        InteractionMediaContent block = kind switch
        {
            "image" => new InteractionImageContent { Resolution = resolution },
            "video" => new InteractionVideoContent { Resolution = resolution },
            "document" => new InteractionDocumentContent { Resolution = resolution },
            _ => new InteractionAudioContent()
        };
        block.MimeType = mediaType;
        block.Data = data;
        block.Uri = uri;
        return block;
    }

    private static string Kind(string mediaType)
    {
        var slash = mediaType.IndexOf('/');
        var top = slash < 0 ? mediaType : mediaType[..slash];
        return top.ToLowerInvariant() switch
        {
            "image" => "image",
            "audio" => "audio",
            "video" => "video",
            "application" when !mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) => "document",
            _ => throw new NotSupportedException(
                $"Media type '{mediaType}' is not supported as decision input by {Protocol}: " +
                "it takes images, audio, video, and PDF and office documents.")
        };
    }

    private static string MediaUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps)
            throw new NotSupportedException(
                $"Decision input at '{uri}' is not supported by {Protocol}: it takes HTTPS addresses (public, signed, " +
                "Files API or YouTube), not gs:// or other schemes. Send the bytes as DataContent instead.");
        return uri.AbsoluteUri;
    }

    private string FileUri(string fileId)
    {
        if (Uri.TryCreate(fileId, UriKind.Absolute, out var absolute))
            return MediaUri(absolute);
        return _baseUrl + (fileId.StartsWith("files/", StringComparison.Ordinal) ? fileId : "files/" + fileId);
    }

    private static string? Resolution(AIContent content, string kind)
    {
        if (content.AdditionalProperties is null ||
            !content.AdditionalProperties.TryGetValue(ResolutionKey, out var value) || value is null)
            return null;
        var resolution = value.ToString()!.Trim().ToLowerInvariant();
        if (resolution.StartsWith("media_resolution_", StringComparison.Ordinal))
            resolution = resolution["media_resolution_".Length..];
        if (resolution is "unspecified" or "")
            return null;
        if (kind == "audio")
            throw new ArgumentException($"{Protocol} takes no resolution for audio.", nameof(content));
        return resolution switch
        {
            "low" or "medium" or "high" => resolution,
            "ultra_high" when kind == "image" => resolution,
            "ultra_high" => throw new ArgumentException(
                $"Resolution ultra_high is for images only; {Protocol} takes low, medium or high for {kind}.", nameof(content)),
            _ => throw new ArgumentException(
                $"Media resolution '{value}' is not one of low, medium, high or ultra_high.", nameof(content))
        };
    }

    private static void CheckQuestions(DecisionRequest request)
    {
        foreach (var question in request.Questions)
        {
            switch (question)
            {
                case MeaiChoiceQuestion choice:
                    if (choice.Candidates.Count < 2)
                        throw new ArgumentException(
                            $"Decision question '{choice.Id}' has {choice.Candidates.Count} candidates; {Protocol} takes at least 2.",
                            nameof(request));
                    foreach (var candidate in choice.Candidates)
                    {
                        var id = candidate.Id;
                        string? problem =
                            id.Length == 0 ? "is empty" :
                            char.IsWhiteSpace(id[0]) || char.IsWhiteSpace(id[^1]) ? "starts or ends with whitespace" :
                            id.Any(char.IsControl) ? "holds a control character" :
                            null;
                        if (problem is not null)
                            throw new ArgumentException(
                                $"Decision question '{choice.Id}' has a candidate id that {problem}; {Protocol} does not accept it.",
                                nameof(request));
                    }

                    break;
                case MeaiScoreQuestion score when score.Levels.Count < 2:
                    throw new ArgumentException(
                        $"Decision question '{score.Id}' has {score.Levels.Count} levels; {Protocol} takes at least 2.",
                        nameof(request));
            }
        }
    }

    private static GoogleQuestion WriteQuestion(MeaiQuestion question)
    {
        var instructions = InteractionInput.FromText(DecisionWireReader.RequiredInstructions(question, Protocol));
        switch (question)
        {
            case BinaryDecisionQuestion binary:
                NoulCriteria? criteria = binary.TrueDescription is null && binary.FalseDescription is null
                    ? null
                    : new NoulCriteria
                    {
                        TrueDescription = binary.TrueDescription is { } whenTrue
                            ? DecisionWireReader.Text(whenTrue, "decision descriptions", Protocol)
                            : null,
                        FalseDescription = binary.FalseDescription is { } whenFalse
                            ? DecisionWireReader.Text(whenFalse, "decision descriptions", Protocol)
                            : null
                    };
                return new NoulDecisionQuestion { Instructions = instructions, Criteria = criteria };
            case MeaiChoiceQuestion choice:
                return new GoogleChoiceQuestion
                {
                    Instructions = instructions,
                    Criteria = choice.Candidates.ToDictionary(
                        candidate => candidate.Id,
                        candidate => DecisionWireReader.Text(candidate.Description, "decision descriptions", Protocol),
                        StringComparer.Ordinal)
                };
            case MeaiScoreQuestion score:
                return new GoogleScoreQuestion
                {
                    Instructions = instructions,
                    Criteria = score.Levels
                        .Select(level => DecisionWireReader.Text(level.Description, "decision descriptions", Protocol))
                        .ToList()
                };
            default:
                throw new NotSupportedException(
                    $"Decision questions of type '{question.GetType().Name}' are not supported by {Protocol}.");
        }
    }

    private DecisionResponse ReadResponse(DecisionRequest request, CreateDecisionResponse response, string model)
    {
        if (response.PromptFeedback is { BlockReason: { Length: > 0 } reason } feedback)
        {
            var blocked = request.Questions.Select(question =>
            {
                var properties = new AdditionalPropertiesDictionary { [BlockReasonKey] = reason };
                if (feedback.BlockReasonMessage is { } message)
                    properties[BlockReasonMessageKey] = message;
                return (MeaiAnswer)new UnansweredDecisionAnswer(question.Id, question.Kind)
                {
                    Reason = InputBlocked,
                    AdditionalProperties = properties
                };
            }).ToList();
            return new DecisionResponse(blocked)
            {
                ModelId = model,
                Usage = ReadUsage(response.Usage),
                RawRepresentation = response
            };
        }

        var answers = response.Answers ?? throw _reader.Invalid("the response has no answers object");
        var result = new List<MeaiAnswer>(request.Questions.Count);
        for (var index = 0; index < request.Questions.Count; index++)
        {
            // The shared reader checks every dialect's answers alike, so each SDK answer is read as the JSON it came as.
            JsonElement? wireAnswer = answers.TryGetValue(WireId(index), out var answer) && answer is not null
                ? JsonSerializer.SerializeToElement(answer, AgentApisSerializerContext.Default.DecisionAnswer)
                : null;
            result.Add(_reader.Read(request.Questions[index], wireAnswer));
        }

        return new DecisionResponse(result)
        {
            ModelId = model,
            Usage = ReadUsage(response.Usage),
            RawRepresentation = response
        };
    }

    private UsageDetails? ReadUsage(InteractionUsage? usage)
    {
        if (usage is null)
            return null;
        long? Count(int? tokens, string name) => tokens is < 0
            ? throw _reader.Invalid($"the usage's {name} is negative")
            : tokens;

        var input = Count(usage.TotalInputTokens, "total_input_tokens");
        var output = Count(usage.TotalOutputTokens, "total_output_tokens");
        var total = Count(usage.TotalTokens, "total_tokens");
        AdditionalPropertiesDictionary<long>? byModality = null;
        void ReadModalities(IEnumerable<InteractionModalityTokens>? modalities, string suffix)
        {
            foreach (var entry in modalities ?? [])
            {
                if (string.IsNullOrEmpty(entry.Modality) || Count(entry.Tokens, "tokens") is not { } tokens)
                    continue;
                (byModality ??= new())[$"{entry.Modality.ToLowerInvariant()}_{suffix}"] = tokens;
            }
        }

        ReadModalities(usage.InputTokensByModality, "prompt_tokens");
        ReadModalities(usage.CachedTokensByModality, "cached_tokens");
        return new UsageDetails
        {
            InputTokenCount = input,
            OutputTokenCount = output,
            TotalTokenCount = total ?? (input is null && output is null ? null : (input ?? 0) + (output ?? 0)),
            CachedInputTokenCount = Count(usage.TotalCachedTokens, "total_cached_tokens"),
            ReasoningTokenCount = Count(usage.TotalThoughtTokens, "total_thought_tokens"),
            AdditionalCounts = byModality
        };
    }

    /// <summary>
    /// Sends the SDK's requests through the caller's <see cref="HttpClient"/>, at the configured address, and turns the
    /// endpoint's safety errors into the blocked response the SDK reads: the SDK's error parser drops their string
    /// codes, which tell a blocked input from a bad request.
    /// </summary>
    private sealed class DecisionsTransport(HttpClient inner, Uri? endpoint) : HttpMessageHandler
    {
        private static readonly HashSet<string> SafetyCodes = new(StringComparer.OrdinalIgnoreCase)
        {
            "safety", "prohibited_content", "blocklist", "image_safety", "content_blocked"
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // The outer HttpClient has marked the SDK's message sent, so the caller's client gets a copy of it.
            using var forwarded = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Content = request.Content,
                Version = request.Version,
                VersionPolicy = request.VersionPolicy
            };
            foreach (var header in request.Headers)
                forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
            foreach (var option in request.Options)
                ((IDictionary<string, object?>)forwarded.Options)[option.Key] = option.Value;
            if (endpoint is not null && request.RequestUri is { IsAbsoluteUri: true } uri)
                forwarded.RequestUri = new Uri(endpoint.GetLeftPart(UriPartial.Path).TrimEnd('/') + uri.PathAndQuery);

            var response = await inner.SendAsync(forwarded, cancellationToken).ConfigureAwait(false);
            forwarded.Content = null; // the SDK's message owns the content
            if (response.StatusCode != HttpStatusCode.BadRequest)
                return response;

            await response.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (SafetyBlock(body) is not { } blocked)
                return response;

            var feedback = new System.Text.Json.Nodes.JsonObject
            {
                ["prompt_feedback"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["block_reason"] = blocked.Reason,
                    ["block_reason_message"] = blocked.Message
                }
            };
            response.Dispose();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(feedback.ToJsonString(), Encoding.UTF8, "application/json")
            };
        }

        private static (string Reason, string? Message)? SafetyBlock(string body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
                    SafetyCodes.Contains(code.GetString()!))
                {
                    return (code.GetString()!.ToLowerInvariant(),
                        error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                            ? message.GetString()
                            : null);
                }
            }
            catch (JsonException)
            {
            }

            return null;
        }
    }
}

