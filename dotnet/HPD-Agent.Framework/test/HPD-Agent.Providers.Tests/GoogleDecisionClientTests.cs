#pragma warning disable MEAI001 // Decision clients are an experimental Microsoft.Extensions.AI contract.
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Providers;
using HPD.Agent.Providers.GoogleAI;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Tests;

/// <summary>
/// <see cref="GoogleDecisionClient"/> speaks the Gemini API's decisions endpoint, and the <c>google-ai</c> provider
/// creates it.
/// </summary>
public sealed class GoogleDecisionClientTests
{
    /// <summary>The body the endpoint answered a recorded triage request with, its probabilities unrounded.</summary>
    private const string RecordedResponse = """
        {
          "answers": {
            "q0": { "confidence": 0.9830831764080006, "noul": 0.9830831764080006, "type": "noul" },
            "q2": { "confidence": 0.7177949412677748, "score": 1.1171219130010348,
                    "probabilities": { "0": 0.0825415728655953, "1": 0.7177949412677748, "2": 0.19966348586662996 },
                    "legend": { "1": "Should be handled today", "2": "Needs a reply within the hour", "0": "Can wait a week" },
                    "type": "score" },
            "q1": { "confidence": 0.8778519632794022, "choice": "bugs",
                    "probabilities": { "billing": 0.12214803672059774, "bugs": 0.8778519632794022 },
                    "type": "choice" }
          },
          "usage": { "total_tokens": 378, "total_input_tokens": 378,
                     "input_tokens_by_modality": [ { "modality": "text", "tokens": 106 }, { "modality": "image", "tokens": 272 } ],
                     "total_output_tokens": 0 }
        }
        """;

    [Fact]
    public async Task ARequest_IsSentInTheGeminiShape()
    {
        var server = new FakeServer(RecordedResponse);
        using var client = NewClient(server);

        await client.GetDecisionAsync(Request());

        var sent = Assert.Single(server.Requests);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/decisions", sent.Uri.ToString());
        var body = JsonNode.Parse(sent.Body)!;
        Assert.Equal("gemini-decision-1", (string)body["model"]!);
        Assert.Equal("The app crashes when I pay.", (string)body["input"]!);
        var questions = body["questions"]!.AsObject();
        Assert.Equal(["q0", "q1", "q2"], questions.Select(question => question.Key));
        AssertJson(
            """{"type":"noul","instructions":"Is it urgent?","criteria":{"true_description":"Someone is blocked.","false_description":"It can wait."}}""",
            questions["q0"]!);
        AssertJson(
            """{"type":"choice","instructions":"Which team owns it?","criteria":{"billing":"Payments.","bugs":"Defects."}}""",
            questions["q1"]!);
        AssertJson(
            """{"type":"score","instructions":"How soon?","criteria":["Can wait a week","Should be handled today","Needs a reply within the hour"]}""",
            questions["q2"]!);
    }

    [Fact]
    public async Task Answers_AreReadBackByTheirWireIds()
    {
        var server = new FakeServer(RecordedResponse);
        using var client = NewClient(server);

        var response = await client.GetDecisionAsync(Request());

        Assert.Equal("gemini-decision-1", response.ModelId);
        var urgent = Assert.IsType<BinaryDecisionAnswer>(response.GetAnswer("urgent"));
        Assert.Equal(0.9830831764080006, urgent.TrueProbability);
        Assert.Equal(0.9830831764080006, urgent.AdditionalProperties![SystemOneDecisionClient.ConfidenceKey]);
        Assert.Equal("bugs", Assert.IsType<ChoiceDecisionAnswer>(response.GetAnswer("team")).SelectedCandidateId);
        var soon = Assert.IsType<ScoreDecisionAnswer>(response.GetAnswer("soon"));
        Assert.Equal(1.1171219130010348, soon.Score);
        Assert.Equal(["week", "today", "hour"], soon.Probabilities.Select(probability => probability.Id));
        Assert.Equal(
            "Should be handled today",
            ((Dictionary<string, JsonElement>)soon.AdditionalProperties![SystemOneDecisionClient.LegendKey])["today"].GetString());
    }

    [Fact]
    public async Task Usage_IncludesTokensPerModality()
    {
        var server = new FakeServer(RecordedResponse);
        using var client = NewClient(server);

        var usage = (await client.GetDecisionAsync(Request())).Usage!;

        Assert.Equal((378L, 0L, 378L), (usage.InputTokenCount, usage.OutputTokenCount, usage.TotalTokenCount));
        Assert.Equal(106L, usage.AdditionalCounts!["text_prompt_tokens"]);
        Assert.Equal(272L, usage.AdditionalCounts["image_prompt_tokens"]);
    }

    [Fact]
    public async Task Images_AreSentAsBlocksAfterTheTextBeforeThem()
    {
        var server = new FakeServer("""{ "answers": { "q0": { "type": "noul", "noul": 0.5 } } }""");
        using var client = NewClient(server);
        var photo = new DataContent(new byte[] { 0xFF, 0xD8 }, "image/jpeg")
        {
            AdditionalProperties = new() { [GoogleDecisionClient.ResolutionKey] = "MEDIA_RESOLUTION_LOW" }
        };
        var request = new DecisionRequest([new BinaryDecisionQuestion("kiwi", "Is this a kiwi?")])
        {
            State = JsonSerializer.SerializeToElement("Photo from the customer:"),
            Contents = [photo, new TextContent("Sent on Tuesday.")]
        };

        await client.GetDecisionAsync(request);

        AssertJson(
            """[{"type":"text","text":"Photo from the customer:"},""" +
            """{"type":"image","data":"/9g=","mime_type":"image/jpeg","resolution":"low"},""" +
            """{"type":"text","text":"Sent on Tuesday."}]""",
            JsonNode.Parse(server.Requests[0].Body)!["input"]!);
    }

    [Fact]
    public async Task AudioVideoDocumentsAndFiles_AreSentAsTheirBlocks()
    {
        var server = new FakeServer("""{ "answers": { "q0": { "type": "noul", "noul": 0.5 } } }""");
        using var client = NewClient(server);
        var request = new DecisionRequest([new BinaryDecisionQuestion("urgent", "Urgent?")])
        {
            Contents =
            [
                new DataContent(Encoding.ASCII.GetBytes("%PDF"), "application/pdf")
                {
                    AdditionalProperties = new() { [GoogleDecisionClient.ResolutionKey] = "low" }
                },
                new UriContent("https://www.youtube.com/watch?v=abc", "video/mp4"),
                new HostedFileContent("files/call-123") { MediaType = "audio/mp3" }
            ]
        };

        await client.GetDecisionAsync(request);

        AssertJson(
            """[{"type":"document","data":"JVBERg==","mime_type":"application/pdf","resolution":"low"},""" +
            """{"type":"video","uri":"https://www.youtube.com/watch?v=abc","mime_type":"video/mp4"},""" +
            """{"type":"audio","uri":"https://generativelanguage.googleapis.com/v1beta/files/call-123","mime_type":"audio/mp3"}]""",
            JsonNode.Parse(server.Requests[0].Body)!["input"]!);
    }

    public static TheoryData<AIContent> RefusedInputs() => new()
    {
        new DataContent(new byte[] { 1 }, "application/octet-stream"),
        new DataContent(new byte[] { 1 }, "text/csv"),
        new UriContent("gs://bucket/photo.jpg", "image/jpeg"),
        new FunctionCallContent("call", "lookup")
    };

    [Theory]
    [MemberData(nameof(RefusedInputs))]
    public async Task InputTheEndpointDoesNotTake_IsRefusedBeforeSending(AIContent content)
    {
        var server = new FakeServer(RecordedResponse);
        using var client = NewClient(server);
        var request = new DecisionRequest([new BinaryDecisionQuestion("urgent", "Urgent?")]) { Contents = [content] };

        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetDecisionAsync(request));
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData("audio/mp3", "low")]
    [InlineData("video/mp4", "ultra_high")]
    public async Task AResolutionTheMediumDoesNotTake_IsRefused(string mediaType, string resolution)
    {
        var server = new FakeServer(RecordedResponse);
        using var client = NewClient(server);
        var request = new DecisionRequest([new BinaryDecisionQuestion("urgent", "Urgent?")])
        {
            Contents = [new DataContent(new byte[] { 1 }, mediaType) { AdditionalProperties = new() { [GoogleDecisionClient.ResolutionKey] = resolution } }]
        };

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetDecisionAsync(request));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ABlockedInput_LeavesEveryQuestionUnanswered()
    {
        var server = new FakeServer("""
            { "prompt_feedback": { "block_reason": "prohibited_content", "block_reason_message": "Blocked." },
              "usage": { "total_input_tokens": 12, "total_output_tokens": 0, "total_tokens": 12 } }
            """);
        using var client = NewClient(server);

        var response = await client.GetDecisionAsync(Request());

        Assert.All(response.Answers, answer =>
        {
            var unanswered = Assert.IsType<UnansweredDecisionAnswer>(answer);
            Assert.Equal(GoogleDecisionClient.InputBlocked, unanswered.Reason);
            Assert.Equal("prohibited_content", unanswered.AdditionalProperties![GoogleDecisionClient.BlockReasonKey]);
            Assert.Equal("Blocked.", unanswered.AdditionalProperties[GoogleDecisionClient.BlockReasonMessageKey]);
        });
        Assert.Equal(12L, response.Usage!.InputTokenCount);
    }

    [Fact]
    public async Task ASafetyError_LeavesEveryQuestionUnanswered()
    {
        var server = new FakeServer(
            """{ "error": { "code": "image_safety", "message": "The image was blocked." } }""", HttpStatusCode.BadRequest);
        using var client = NewClient(server);

        var response = await client.GetDecisionAsync(Request());

        Assert.Equal(3, response.Answers.Count);
        Assert.All(response.Answers, answer => Assert.Equal(
            "image_safety", Assert.IsType<UnansweredDecisionAnswer>(answer).AdditionalProperties![GoogleDecisionClient.BlockReasonKey]));
    }

    [Fact]
    public async Task AnInvalidRequestError_IsStillThrown()
    {
        var server = new FakeServer(
            """{ "error": { "code": "invalid_argument", "message": "questions must not be empty" } }""", HttpStatusCode.BadRequest);
        using var client = NewClient(server);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetDecisionAsync(Request()));

        Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
    }

    [Fact]
    public async Task CachedAndThoughtTokens_AreReported()
    {
        var server = new FakeServer("""
            { "answers": { "q0": { "type": "noul", "noul": 0.5 } },
              "usage": { "total_input_tokens": 100, "total_output_tokens": 0, "total_cached_tokens": 40, "total_thought_tokens": 3,
                         "cached_tokens_by_modality": [ { "modality": "IMAGE", "tokens": 40 } ] } }
            """);
        using var client = NewClient(server);

        var usage = (await client.GetDecisionAsync(Request())).Usage!;

        Assert.Equal((40L, 3L), (usage.CachedInputTokenCount, usage.ReasoningTokenCount));
        Assert.Equal(40L, usage.AdditionalCounts!["image_cached_tokens"]);
    }

    [Fact]
    public async Task ADistributionShortOfOne_IsRefused()
    {
        // The endpoint sends unrounded probabilities, so the rounding allowance System One backends get does not apply.
        var server = new FakeServer("""
            { "answers": { "q0": { "type": "choice", "choice": "billing", "confidence": 0.9,
                                   "probabilities": { "billing": 0.9, "bugs": 0.095 } } } }
            """);
        using var client = NewClient(server);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetDecisionAsync(new DecisionRequest([Team()]) { Contents = [new TextContent("x")] }));

        Assert.Contains("sum to", failure.Message);
    }

    [Fact]
    public async Task TheEndpointsLimits_AreCheckedBeforeSending()
    {
        var server = new FakeServer(RecordedResponse);
        using var client = NewClient(server);
        var tooMany = new DecisionRequest(
            Enumerable.Range(0, 1001).Select(index => (DecisionQuestion)new BinaryDecisionQuestion($"u{index}", "Urgent?")).ToArray())
        {
            Contents = [new TextContent("x")]
        };
        var longId = new DecisionRequest(
        [
            new ChoiceDecisionQuestion("handling",
                [new DecisionCandidate("refund", "Refund."), new DecisionCandidate("refund the customer " + new string('x', 120), "Long.")],
                "How should we handle this?")
        ])
        {
            Contents = [new TextContent("x")]
        };

        DecisionRequest WithCandidates(params string[] ids) => new(
        [
            new ChoiceDecisionQuestion("handling", ids.Select(id => new DecisionCandidate(id, "An option.")).ToArray(), "How?")
        ])
        {
            Contents = [new TextContent("x")]
        };

        Assert.Contains("at least 2", (await Assert.ThrowsAsync<ArgumentException>(() => client.GetDecisionAsync(WithCandidates("only")))).Message);
        Assert.Contains("whitespace", (await Assert.ThrowsAsync<ArgumentException>(() => client.GetDecisionAsync(WithCandidates("refund ", "keep")))).Message);
        Assert.Contains("control", (await Assert.ThrowsAsync<ArgumentException>(() => client.GetDecisionAsync(WithCandidates("re\tfund", "keep")))).Message);
        Assert.Contains("at most 1000", (await Assert.ThrowsAsync<ArgumentException>(() => client.GetDecisionAsync(tooMany))).Message);
        Assert.Contains("at most 128", (await Assert.ThrowsAsync<ArgumentException>(() => client.GetDecisionAsync(longId))).Message);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ARawRepresentation_CannotReplaceTheQuestions()
    {
        var server = new FakeServer(RecordedResponse);
        using var client = NewClient(server);

        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetDecisionAsync(Request(), new DecisionOptions
        {
            RawRepresentationFactory = _ => new JsonObject { ["Questions"] = new JsonObject() }
        }));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task AQuestionLeftOut_IsUnanswered()
    {
        var server = new FakeServer("""{ "answers": { "q0": { "type": "noul", "noul": 0.2 } } }""");
        using var client = NewClient(server);

        var response = await client.GetDecisionAsync(Request());

        Assert.IsType<UnansweredDecisionAnswer>(response.GetAnswer("team"));
        Assert.Null(response.Usage);
    }

    [Fact]
    public async Task TheApiKeyAndAProxyAddress_AreUsed()
    {
        var server = new FakeServer(RecordedResponse);
        using var client = NewClient(server, new Uri("https://proxy.example.test/gemini/"));

        await client.GetDecisionAsync(Request());

        var sent = Assert.Single(server.Requests);
        Assert.Equal("https://proxy.example.test/gemini/v1beta/decisions", sent.Uri.ToString());
        Assert.Equal("google-test-key", sent.ApiKey);
        Assert.Equal(sent.Uri, client.RequestUri);
    }

    [Fact]
    public async Task ARawRepresentation_AddsBodyFields()
    {
        var server = new FakeServer(RecordedResponse);
        using var client = NewClient(server);

        await client.GetDecisionAsync(Request(), new DecisionOptions
        {
            RawRepresentationFactory = _ => new JsonObject { ["labels"] = new JsonObject { ["team"] = "support" } }
        });

        Assert.Equal("support", (string)JsonNode.Parse(server.Requests[0].Body)!["labels"]!["team"]!);
    }

    [Fact]
    public async Task ARateLimit_KeepsItsStatusAndBody()
    {
        var server = new FakeServer(
            """{ "error": { "message": "Rate limit exceeded for model gemini-decision-1.", "code": "too_many_requests" } }""",
            HttpStatusCode.TooManyRequests);
        using var client = NewClient(server);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetDecisionAsync(Request()));

        Assert.Equal(HttpStatusCode.TooManyRequests, failure.StatusCode);
        Assert.Contains("Rate limit exceeded", failure.Message);
        Assert.IsType<GenerativeAI.Exceptions.ApiException>(failure.InnerException);
    }

    [Fact]
    public async Task GoogleAI_SendsDecisionsWithTheApiKey()
    {
        var server = new FakeServer(RecordedResponse);
        var config = new AgentConfig { Name = "decider" }.WithGoogleAI(
            "gemini-2.5-flash", "google-test-key", configure: google => google.ApiVersion = "v1alpha");
        config = config with { Clients = config.Clients with { Decision = new DecisionClientConfig
        {
            Provider = config.Clients.Chat!.Provider,
            ProviderConfig = new GoogleAIProviderConfig { ApiVersion = "v1beta" },
            ModelName = "gemini-decision-1"
        } } };

        var decisions = await ResolveAsync(config, server);
        await decisions.GetDecisionAsync(Request());

        var sent = Assert.Single(server.Requests);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/decisions", sent.Uri.ToString());
        Assert.Equal("google-test-key", sent.ApiKey);
        Assert.Equal("gemini-decision-1", (string)JsonNode.Parse(sent.Body)!["model"]!);
        Assert.Equal("google-ai", decisions.GetService<DecisionClientMetadata>()!.ProviderName);
    }

    private static async Task<IDecisionClient> ResolveAsync(AgentConfig config, FakeServer server)
    {
        var runtime = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity("HPD-Agent.Providers.Tests")
            .WithServiceProvider(new HttpServices(server))
            .AddAgent("decider", config)
            .BuildAsync(CancellationToken.None);
        var clients = await runtime.AcquireClientsAsync("decider");
        return (await clients.GetDecisionClientAsync())
            ?? throw new InvalidOperationException("The agent has no decision client.");
    }

    private static GoogleDecisionClient NewClient(FakeServer server, Uri? endpoint = null) =>
        new(new GenerativeAI.GoogleAIPlatformAdapter("google-test-key", "v1beta"), server.Client(), "gemini-decision-1", endpoint);

    private static void AssertJson(string expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"Expected {expected}\nActual   {actual?.ToJsonString()}");

    private static DecisionRequest Request() =>
        new([
            new BinaryDecisionQuestion("urgent", "Is it urgent?", "Someone is blocked.", "It can wait."),
            Team(),
            new ScoreDecisionQuestion("soon",
            [
                new DecisionScoreLevel("week", "Can wait a week"),
                new DecisionScoreLevel("today", "Should be handled today"),
                new DecisionScoreLevel("hour", "Needs a reply within the hour")
            ], "How soon?")
        ])
        {
            Contents = [new TextContent("The app crashes when I pay.")]
        };

    private static ChoiceDecisionQuestion Team() =>
        new("team", [new DecisionCandidate("billing", "Payments."), new DecisionCandidate("bugs", "Defects.")], "Which team owns it?");

    private sealed record SentRequest(Uri Uri, string? ApiKey, string Body);

    private sealed class FakeServer(string responseBody, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        public HttpClient Client() => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var key = request.Headers.TryGetValues("x-goog-api-key", out var values) ? values.Single() : null;
            Requests.Add(new(request.RequestUri!, key, body));
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class HttpServices(FakeServer server) : IServiceProvider, IHttpClientFactory
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IHttpClientFactory))
                return this;
            return serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                ? Array.CreateInstance(serviceType.GetGenericArguments()[0], 0)
                : null;
        }

        public HttpClient CreateClient(string name) => server.Client();
    }
}
