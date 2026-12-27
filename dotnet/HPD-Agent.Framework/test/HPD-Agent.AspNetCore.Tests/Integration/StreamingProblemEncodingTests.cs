using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using HPD.Agent;
using HPD.Agent.AspNetCore.DependencyInjection;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>
/// The streaming and middleware-response endpoints encode every failure as a ProblemDetails body with a <c>code</c>
/// extension and the full <c>errors</c> map, and end an SSE stream that fails mid-way with a typed terminal event.
/// </summary>
public sealed class StreamingProblemEncodingTests : IDisposable
{
    private static readonly AgentInputCodec InputCodec = new(ProviderComposition.Create([]));

    private readonly FakeStreaming _streaming = new();
    private readonly FakeResponses _responses = new();
    private readonly TestWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public StreamingProblemEncodingTests()
    {
        _factory = new TestWebApplicationFactory(services =>
            services.AddSingleton<IHPDAgentHostingServicesProvider>(sp =>
                new FakingProvider(
                    new HPDAgentHostingServicesProvider(sp.GetRequiredService<HPDAgentRuntimeRegistry>()),
                    _streaming,
                    _responses)));
        _client = _factory.CreateClient();
    }

    public void Dispose() => _factory.Dispose();

    // --- /inputs ---

    [Fact]
    public async Task Inputs_ServiceInternalInputRefusal_KeepsItsCode()
    {
        _streaming.Submit = (_, _, _) => AgentServiceResult<InputSubmissionDto>.Validation(
            "InternalInput", "This input is reserved for the internal runtime.");

        var response = await PostAsync("/sessions/s/threads/t/inputs", """{"text":"hi"}""");

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "InternalInput");
    }

    [Fact]
    public async Task Inputs_ServiceUnsupportedInputRefusal_KeepsItsCode()
    {
        _streaming.Submit = (_, _, _) => AgentServiceResult<InputSubmissionDto>.Validation(
            "UnsupportedInput", "This runtime does not handle 'X' inputs.");

        var response = await PostAsync("/sessions/s/threads/t/inputs", """{"text":"hi"}""");

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "UnsupportedInput");
    }

    [Fact]
    public async Task Inputs_ServiceConflict_IsAProblemWithCodeAndErrors()
    {
        _streaming.Submit = (_, _, _) => AgentServiceResult<InputSubmissionDto>.ConflictWith("Busy", "The thread is busy.");

        var response = await PostAsync("/sessions/s/threads/t/inputs", """{"text":"hi"}""");

        var body = await AssertProblemAsync(response, HttpStatusCode.Conflict, "Busy");
        body.GetProperty("errors").GetProperty("Busy")[0].GetString().Should().Be("The thread is busy.");
    }

    [Fact]
    public async Task Inputs_UnknownInputType_IsUnsupportedInput()
    {
        var response = await PostAsync(
            "/sessions/s/threads/t/inputs",
            """{"version":"1.0","type":"NO_SUCH_INPUT"}""");

        var body = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "UnsupportedInput");
        body.GetProperty("errors").GetProperty("UnsupportedInput")[0].GetString().Should().Contain("NO_SUCH_INPUT");
        _streaming.SubmitCalls.Should().Be(0);
    }

    [Fact]
    public async Task Inputs_MalformedTypedEnvelope_IsInvalidInput()
    {
        var response = await PostAsync("/sessions/s/threads/t/inputs", """{"type":42}""");

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "InvalidInput");
        _streaming.SubmitCalls.Should().Be(0);
    }

    [Fact]
    public async Task Inputs_SubAgentRunConfigThatIsNoObject_IsInvalidInput()
    {
        var response = await PostAsync(
            "/sessions/s/threads/t/inputs",
            """{"version":"1.0","type":"USER_MESSAGES_INPUT","messages":[],"subAgentRunConfigs":[5]}""");

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "InvalidInput");
        _streaming.SubmitCalls.Should().Be(0);
    }

    [Fact]
    public async Task Inputs_NonObjectBody_IsInvalidInput()
    {
        var response = await PostAsync("/sessions/s/threads/t/inputs", "[1]");

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "InvalidInput");
    }

    [Fact]
    public async Task Inputs_TextShapeWithoutText_IsInvalidInput()
    {
        var response = await PostAsync("/sessions/s/threads/t/inputs", """{"clientInputId":"c"}""");

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "InvalidInput");
    }

    [Fact]
    public async Task Inputs_ReservedInputIsPassedToTheServiceSoItAnswersInternalInput()
    {
        // The endpoint no longer pre-filters with the public-only codec: the service owns that decision.
        var internalInput = _factory.Server.Services.GetRequiredService<HPDApplicationComposition>()
            .Inputs.Inputs.FirstOrDefault(input => !input.IsPublic);
        if (internalInput is null)
            return; // no reserved input in this composition
        _streaming.Submit = (_, _, _) => AgentServiceResult<InputSubmissionDto>.Validation("InternalInput", "reserved");

        var response = await PostAsync(
            "/sessions/s/threads/t/inputs",
            $$"""{"version":"1.0","type":"{{internalInput.Discriminator}}"}""");

        // Either the envelope was complete enough to reach the service, or it is refused as malformed: never a bare 400.
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.TryGetProperty("code", out var code).Should().BeTrue();
        code.GetString().Should().BeOneOf("InternalInput", "InvalidInput");
    }

    [Fact]
    public async Task Inputs_ReservedInputWithAnUndeserializablePayload_IsInternalInputNot500()
    {
        // RespondInputEvent carries an abstract AgentEvent: the codec cannot read it, which used to surface as a 500.
        var respond = _factory.Server.Services.GetRequiredService<HPDApplicationComposition>()
            .Inputs.Inputs.First(input => input.InputType == typeof(RespondInputEvent));

        var response = await PostAsync(
            "/sessions/s/threads/t/inputs",
            $$$"""{"version":"1.0","type":"{{{respond.Discriminator}}}","response":{"type":"permission-response"}}""");

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "InternalInput");
    }

    // --- /context-usage ---

    [Fact]
    public async Task ContextUsage_ReadsRunConfigWithTheProviderAwareSerializer()
    {
        AgentRunConfig? seen = null;
        _streaming.Estimate = (_, _, runConfig) =>
        {
            seen = runConfig;
            return AgentServiceResult<ThreadContextUsage>.NotFound;
        };
        var runConfig = new AgentRunConfig { Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() } };
        var json = HpdAgentConfigSerializer.Serialize(runConfig, _factory.Server.Services
            .GetRequiredService<HPDApplicationComposition>().Providers);

        var response = await PostAsync("/sessions/s/threads/t/context-usage", $$"""{"runConfig":{{json}}}""");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        seen.Should().NotBeNull();
        seen!.Clients.Chat!.Provider!.Key.Should().Be("test");
        seen.Clients.Chat.ModelName.Should().Be("test-model");
    }

    [Fact]
    public async Task ContextUsage_UnreadableRunConfig_IsAValidationProblem()
    {
        var response = await PostAsync("/sessions/s/threads/t/context-usage", """{"runConfig":"nope"}""");

        var body = await AssertProblemAsync(response, HttpStatusCode.BadRequest, null);
        body.GetProperty("code").GetString().Should().NotBeNullOrEmpty();
        _streaming.EstimateCalls.Should().Be(0);
    }

    [Fact]
    public async Task ContextUsage_ServiceValidation_KeepsCodeAndErrors()
    {
        _streaming.Estimate = (_, _, _) => AgentServiceResult<ThreadContextUsage>.Validation("BadEstimate", "Cannot estimate.");

        var response = await PostAsync("/sessions/s/threads/t/context-usage", "{}");

        var body = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "BadEstimate");
        body.GetProperty("errors").GetProperty("BadEstimate")[0].GetString().Should().Be("Cannot estimate.");
    }

    // --- /responses ---

    [Fact]
    public async Task Responses_ServiceConflict_IsAProblemWithCode()
    {
        _responses.Answer = _ => AgentServiceResult<AgentRespondResult>.ConflictWith("AlreadyAnswered", "Already answered.");
        var evt = new PermissionResponseEvent(RequestId: "r", SourceName: "S", ChoiceId: "allow_once");

        var response = await PostAsync(
            "/sessions/s/threads/t/responses", TestEventApplication.Codec.Serialize(evt));

        var body = await AssertProblemAsync(response, HttpStatusCode.Conflict, "AlreadyAnswered");
        body.GetProperty("errors").GetProperty("AlreadyAnswered")[0].GetString().Should().Be("Already answered.");
    }

    [Fact]
    public async Task Responses_ServiceConflictWithoutCode_StillHasACode()
    {
        _responses.Answer = _ => new(AgentServiceStatus.Conflict, default);
        var evt = new PermissionResponseEvent(RequestId: "r", SourceName: "S", ChoiceId: "allow_once");

        var response = await PostAsync(
            "/sessions/s/threads/t/responses", TestEventApplication.Codec.Serialize(evt));

        await AssertProblemAsync(response, HttpStatusCode.Conflict, "MiddlewareResponseConflict");
    }

    [Fact]
    public async Task Responses_ServiceValidation_KeepsCodeAndErrors()
    {
        _responses.Answer = _ => AgentServiceResult<AgentRespondResult>.Validation("BadAnswer", "Bad answer.");
        var evt = new PermissionResponseEvent(RequestId: "r", SourceName: "S", ChoiceId: "allow_once");

        var response = await PostAsync(
            "/sessions/s/threads/t/responses", TestEventApplication.Codec.Serialize(evt));

        var body = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "BadAnswer");
        body.GetProperty("errors").GetProperty("BadAnswer")[0].GetString().Should().Be("Bad answer.");
    }

    [Fact]
    public async Task Responses_NonResponseEvent_IsAValidationProblem()
    {
        var response = await PostAsync(
            "/sessions/s/threads/t/responses",
            TestEventApplication.Codec.Serialize(new TextDeltaEvent("x", "m")));

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "RequestResponse");
    }

    // --- /events ---

    [Fact]
    public async Task Events_ServiceValidationBeforeTheStream_Is400WithCode()
    {
        _streaming.Observe = (_, _) => AgentServiceResult<IThreadSetObservation>.Validation(
            "InvalidThreadKey", "A complete key is required.");

        var response = await _client.GetAsync("/sessions/s/threads/t/events");

        var body = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "InvalidThreadKey");
        body.GetProperty("errors").GetProperty("InvalidThreadKey")[0].GetString().Should().Be("A complete key is required.");
    }

    [Fact]
    public async Task Events_ServiceConflictBeforeTheStream_Is409WithCode()
    {
        _streaming.Observe = (_, _) => AgentServiceResult<IThreadSetObservation>.ConflictWith("Busy", "Busy.");

        var response = await _client.GetAsync("/sessions/s/threads/t/events");

        await AssertProblemAsync(response, HttpStatusCode.Conflict, "Busy");
    }

    [Fact]
    public async Task Events_UnknownHierarchy_IsAValidationProblem()
    {
        var response = await _client.GetAsync("/sessions/s/threads/t/events?hierarchy=sideways");

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "InvalidEventHierarchy");
    }

    [Theory]
    [InlineData("?from=beginning", "InvalidStreamStart")]
    [InlineData("?from=live&after=3", "InvalidStreamStart")]
    [InlineData("?after=not-a-cursor", "InvalidCursor")]
    public async Task Events_BadStartPosition_IsAValidationProblem(string query, string code)
    {
        _streaming.Observe = (_, _) => throw new InvalidOperationException("must not open an observation");

        var response = await _client.GetAsync("/sessions/s/threads/t/events" + query);

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, code);
    }

    [Fact]
    public async Task Events_FromLive_ReadsFromTheLiveEdge()
    {
        var observation = new FakeObservation(_ => throw new ThreadSetObservationFellBehindException(ThreadSetCursor.Start));
        _streaming.Observe = (_, _) => AgentServiceResult<IThreadSetObservation>.Success(observation);

        var response = await _client.GetAsync("/sessions/s/threads/t/events?from=live");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        observation.Start.Should().BeSameAs(ThreadSetReadStart.Live);
    }

    [Fact]
    public async Task Events_After_ReadsAfterTheCursor()
    {
        var observation = new FakeObservation(_ => throw new ThreadSetObservationFellBehindException(ThreadSetCursor.Start));
        _streaming.Observe = (_, _) => AgentServiceResult<IThreadSetObservation>.Success(observation);

        await _client.GetAsync("/sessions/s/threads/t/events?after=5");

        observation.Start.Should().Be(ThreadSetReadStart.After(
            ThreadSetCursor.Start.With(new ThreadKey("s", "t"), new ThreadJournalCursor(5))));
    }

    [Fact]
    public async Task Events_LastEventIdWinsOverFromLive()
    {
        var observation = new FakeObservation(_ => throw new ThreadSetObservationFellBehindException(ThreadSetCursor.Start));
        _streaming.Observe = (_, _) => AgentServiceResult<IThreadSetObservation>.Success(observation);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/sessions/s/threads/t/events?from=live");
        request.Headers.Add("Last-Event-ID", "5");

        await _client.SendAsync(request);

        observation.Start.Should().NotBeSameAs(ThreadSetReadStart.Live);
    }

    [Fact]
    public async Task Events_FellBehind_SendsATypedTerminalEventAndEndsNormally()
    {
        var committed = ThreadSetCursor.Start.With(new ThreadKey("s", "t"), new ThreadJournalCursor(7));
        var observation = new FakeObservation(_ => throw new ThreadSetObservationFellBehindException(committed));
        _streaming.Observe = (_, _) => AgentServiceResult<IThreadSetObservation>.Success(observation);

        var response = await _client.GetAsync("/sessions/s/threads/t/events");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().EndWith("event: fell-behind\ndata: {\"cursor\":\"7\"}\n\n");
        body.Should().NotContain("id:");
    }

    [Fact]
    public async Task Events_CursorBeyondHead_SendsATypedErrorEvent()
    {
        var thread = new ThreadKey("s", "t");
        var observation = new FakeObservation(_ => throw new ThreadCursorConflictException(
            thread, new ThreadJournalCursor(9), new ThreadJournalCursor(2)));
        _streaming.Observe = (_, _) => AgentServiceResult<IThreadSetObservation>.Success(observation);

        var response = await _client.GetAsync("/sessions/s/threads/t/events?after=9");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var terminal = ReadTerminalEvent(await response.Content.ReadAsStringAsync());
        terminal.Name.Should().Be("error");
        terminal.Data.GetProperty("code").GetString().Should().Be("CursorBeyondHead");
        terminal.Data.GetProperty("message").GetString().Should().Contain("beyond head");
    }

    [Fact]
    public async Task Events_OtherReadFailure_SendsAGenericErrorEvent()
    {
        var observation = new FakeObservation(_ => throw new InvalidOperationException("secret detail"));
        _streaming.Observe = (_, _) => AgentServiceResult<IThreadSetObservation>.Success(observation);

        var response = await _client.GetAsync("/sessions/s/threads/t/events");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var text = await response.Content.ReadAsStringAsync();
        var terminal = ReadTerminalEvent(text);
        terminal.Name.Should().Be("error");
        terminal.Data.GetProperty("code").GetString().Should().Be("StreamFailed");
        text.Should().NotContain("secret detail");
    }

    // --- helpers ---

    private static (string Name, JsonElement Data) ReadTerminalEvent(string body)
    {
        var block = body.TrimEnd('\n').Split("\n\n").Last();
        var lines = block.Split('\n');
        var name = lines.Single(line => line.StartsWith("event: ", StringComparison.Ordinal))[7..];
        var data = lines.Single(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
        return (name, JsonDocument.Parse(data).RootElement.Clone());
    }

    private Task<HttpResponseMessage> PostAsync(string path, string json) =>
        _client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task<JsonElement> AssertProblemAsync(
        HttpResponseMessage response, HttpStatusCode status, string? code)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(status, text);
        var body = JsonDocument.Parse(text).RootElement.Clone();
        body.TryGetProperty("status", out var statusMember).Should().BeTrue(text);
        statusMember.GetInt32().Should().Be((int)status);
        if (code is not null)
            body.GetProperty("code").GetString().Should().Be(code, text);
        return body;
    }

    private sealed class FakingProvider(
        IHPDAgentHostingServicesProvider inner, IAgentStreamingService streaming, IAgentMiddlewareResponseService responses)
        : IHPDAgentHostingServicesProvider
    {
        public HPDAgentHostingServices Get(string name) =>
            inner.Get(name) with { Streaming = streaming, MiddlewareResponses = responses };
    }

    private sealed class FakeResponses : IAgentMiddlewareResponseService
    {
        public Func<IAgentResponseEvent, AgentServiceResult<AgentRespondResult>> Answer { get; set; } =
            _ => throw new InvalidOperationException("not configured");

        public Task<AgentServiceResult<AgentRespondResult>> AnswerRequestAsync(
            string sessionId, string threadId, IAgentResponseEvent response, CancellationToken cancellationToken = default) =>
            Task.FromResult(Answer(response));
    }

    private sealed class FakeStreaming : IAgentStreamingService
    {
        public int SubmitCalls { get; private set; }
        public int EstimateCalls { get; private set; }

        public Func<string, string, AgentInputEvent, AgentServiceResult<InputSubmissionDto>> Submit { get; set; } =
            (_, _, _) => throw new InvalidOperationException("not configured");

        public Func<string, string, AgentRunConfig?, AgentServiceResult<ThreadContextUsage>> Estimate { get; set; } =
            (_, _, _) => throw new InvalidOperationException("not configured");

        public Func<ThreadKey, AgentEventHierarchy, AgentServiceResult<IThreadSetObservation>> Observe { get; set; } =
            (_, _) => throw new InvalidOperationException("not configured");

        public Task<AgentServiceResult<IThreadSetObservation>> ObserveThreadEventsAsync(
            ThreadKey anchor, AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Observe(anchor, hierarchy));

        public Task<AgentServiceResult<InputSubmissionDto>> SubmitInputAsync(
            string sessionId, string threadId, AgentInputEvent input, CancellationToken cancellationToken = default)
        {
            SubmitCalls++;
            return Task.FromResult(Submit(sessionId, threadId, input));
        }

        public Task<AgentServiceResult<ThreadRuntimeStateDto>> GetThreadStateAsync(
            ThreadKey anchor, AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<AgentServiceResult<ThreadContextUsage>> EstimateContextUsageAsync(
            string sessionId, string threadId, AgentRunConfig? runConfig, CancellationToken cancellationToken = default)
        {
            EstimateCalls++;
            return Task.FromResult(Estimate(sessionId, threadId, runConfig));
        }

        public AgentInputEvent ApplyRouteScope(
            AgentInputEvent input, string sessionId, string threadId, string? threadExecutionId = null) => input;
    }

    private sealed class FakeObservation(Func<CancellationToken, ThreadSetDelivery> read) : IThreadSetObservation
    {
        public ThreadSetReadStart? Start { get; private set; }

        public ThreadSetScope Scope { get; } = ThreadSetScope.Thread(new ThreadKey("s", "t"), AgentEventHierarchy.ExactThread);

        public AgentEventCodec EventCodec => TestEventApplication.Codec;

        public async IAsyncEnumerable<ThreadSetDelivery> ReadAsync(
            ThreadSetReadStart? from = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Start = from;
            await Task.Yield();
            yield return read(cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
