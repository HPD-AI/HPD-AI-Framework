using System.Net;
using System.Text;
using FluentAssertions;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using static HPD.Agent.Hosting.Remote.Tests.StreamingTestSupport;

namespace HPD.Agent.Hosting.Remote.Tests;

/// <summary>
/// Submitting input, thread state, context usage, answering requests and falling behind, each compared with the
/// in-process services over the same runtime. The server also hosts an agent whose tool needs permission and one that
/// streams without delay.
/// </summary>
public sealed class StreamingServiceTests : IAsyncLifetime
{
    private const string Asker = "asker";
    private const string Fast = "fast";
    private readonly BurstChatClient _burst = new();
    private RemoteServerFixture _server = null!;

    public async Task InitializeAsync()
    {
        _server = new RemoteServerFixture(configureAgent: runtime =>
        {
            var asker = TestAgentDefinitions.Create(Asker);
            asker = asker with { Functions = asker.Functions.Add(HPDAIFunctionFactory.Create(
                async (_, _, _) => "erased",
                new HPDAIFunctionFactoryOptions
                {
                    Name = "Erase",
                    Description = "Erases a value",
                    FunctionPermission = AIFunctionPermissionDeclaration.Required("Erase")
                })) };
            asker = asker.WithUserQuestions();
            var fast = TestAgentDefinitions.Create(Fast);
            fast = fast.WithChatClientConfig(c => c with { Override = ClientOverride<IChatClient>.Borrow(_burst, "test", "local", "test.chat") });
            runtime.WithPermissions().AddAgent(Asker, asker).AddAgent(Fast, fast);
        });
        await _server.InitializeAsync();
    }

    public Task DisposeAsync() => _server.DisposeAsync();

    // --- submit ---

    [Fact]
    public async Task Submitting_a_message_is_admitted_the_same_way()
    {
        var (session, thread) = await NewThreadAsync(_server);
        _server.FakeChatClient.Clear();
        _server.FakeChatClient.EnqueueTextResponse("ok");

        var remote = await _server.Remote.Streaming.SubmitInputAsync(
            session, thread, _server.Remote.Streaming.ApplyRouteScope(Say("hello", clientInputId: "c-1"), session, thread));
        await _server.WaitForIdleAsync(session, thread);
        var again = await _server.Remote.Streaming.SubmitInputAsync(
            session, thread, _server.Remote.Streaming.ApplyRouteScope(Say("hello", clientInputId: "c-1"), session, thread));

        remote.Status.Should().Be(AgentServiceStatus.Success);
        remote.Value!.Admission.Should().BeOfType<AgentAdmission.Started>();
        again.Value!.Admission.Should().BeOfType<AgentAdmission.Duplicate>("a repeated client input id is deduplicated server-side");
        (await _server.Remote.Threads.GetThreadAsync(session, thread)).Value.Should().NotBeNull();
    }

    [Fact]
    public async Task Refused_submissions_carry_the_same_status_and_code()
    {
        var (session, thread) = await NewThreadAsync(_server);
        var i = _server.InProcess.Streaming;
        var r = _server.Remote.Streaming;

        async Task Same(string because, string sessionId, string threadId, AgentInputEvent input)
        {
            var expected = await i.SubmitInputAsync(sessionId, threadId, i.ApplyRouteScope(input, sessionId, threadId));
            var actual = await r.SubmitInputAsync(sessionId, threadId, r.ApplyRouteScope(input, sessionId, threadId));
            Parity.Same(expected, actual, because);
            expected.Status.Should().NotBe(AgentServiceStatus.Success, because);
        }

        await Same("internal input", session, thread, new RespondInputEvent { Response = new PermissionResponseEvent("p", "s", "allow_once") });
        await Same("missing session", "missing", thread, Say("x"));
        await Same("missing thread", session, "missing", Say("x"));
        await Same("missing agent", session, thread, Say("x", agentId: "nobody"));
        await Same("an execution id", session, thread, Say("x") with { ThreadExecutionId = "e" });
        await Same("ambiguous cancel", session, thread, new CancelInputEvent { ThreadExecutionId = "e", OperationId = "o" });
        await Same("unknown operation", session, thread, new CancelInputEvent { OperationId = "nope" });
        var missingThread = await r.SubmitInputAsync(session, "missing", r.ApplyRouteScope(Say("x"), session, "missing"));
        missingThread.ErrorCode.Should().Be("ThreadNotFound");
        missingThread.ErrorMessage.Should().Contain("missing");
        (await r.SubmitInputAsync("missing", thread, r.ApplyRouteScope(Say("x"), "missing", thread)))
            .ErrorCode.Should().Be("SessionNotFound");
        (await r.SubmitInputAsync(session, thread, new RespondInputEvent { Response = new PermissionResponseEvent("p", "s", "x") }))
            .ErrorCode.Should().Be("InternalInput");
    }

    [Fact]
    public async Task A_cancel_without_a_running_execution_answers_no_active_execution()
    {
        var (session, thread) = await NewThreadAsync(_server);
        var cancel = new CancelInputEvent();

        var expected = await _server.InProcess.Streaming.SubmitInputAsync(session, thread, cancel);
        var actual = await _server.Remote.Streaming.SubmitInputAsync(session, thread, cancel);

        Parity.Same(expected, actual);
        actual.Value!.Admission.Should().BeOfType<AgentAdmission.NoExecution>();
    }

    [Fact]
    public async Task An_unsupported_input_answer_decodes_to_the_service_refusal()
    {
        var handler = new RefusingHandler(_server.Server.CreateHandler());
        var remote = await _server.ConnectAsync(options =>
            options.HttpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });
        var (session, thread) = await NewThreadAsync(_server);

        var result = await remote.Streaming.SubmitInputAsync(session, thread, Say("x"));

        Parity.Same(
            AgentServiceResult<InputSubmissionDto>.Validation("UnsupportedInput", "This runtime does not handle 'X' inputs."),
            result);
    }

    [Fact]
    public async Task Route_scope_is_applied_as_the_server_does()
    {
        var input = Say("x") with { ThreadExecutionId = "from-input" };

        var expected = _server.InProcess.Streaming.ApplyRouteScope(input, "s", "t");
        var actual = _server.Remote.Streaming.ApplyRouteScope(input, "s", "t");
        var scoped = _server.Remote.Streaming.ApplyRouteScope(input, "s", "t", "e");

        actual.Should().BeEquivalentTo(expected, options => options.RespectingRuntimeTypes());
        actual.SessionId.Should().Be("s");
        actual.ThreadId.Should().Be("t");
        actual.ThreadExecutionId.Should().Be("from-input");
        scoped.ThreadExecutionId.Should().Be("e");
        actual.AgentId.Should().BeNull("the agent travels on the input, never on the route");
    }

    // --- state ---

    [Fact]
    public async Task An_idle_threads_state_matches_and_a_missing_one_is_not_found()
    {
        var (session, thread) = await NewThreadAsync(_server);
        _server.FakeChatClient.Clear();
        _server.FakeChatClient.EnqueueTextResponse("done");
        await RunTurnAsync(_server, _server.Remote, session, thread);
        var key = new ThreadKey(session, thread);

        var remote = await _server.Remote.Streaming.GetThreadStateAsync(key);

        Parity.Same(await _server.InProcess.Streaming.GetThreadStateAsync(key), remote);
        remote.Value!.ObservedCursor.SequenceNumber.Should().BeGreaterThan(0);
        remote.Value.ActiveExecution.Should().BeNull();
        remote.Value.PendingRequests.Should().BeEmpty();
        foreach (var missing in new[] { new ThreadKey("missing", "x"), new ThreadKey(session, "missing"), new ThreadKey("", "") })
            Parity.Same(await _server.InProcess.Streaming.GetThreadStateAsync(missing), await _server.Remote.Streaming.GetThreadStateAsync(missing));
        Parity.Same(
            await _server.InProcess.Streaming.GetThreadStateAsync(key, (AgentEventHierarchy)42),
            await _server.Remote.Streaming.GetThreadStateAsync(key, (AgentEventHierarchy)42));
    }

    [Fact]
    public async Task A_pending_permission_request_is_read_back_and_answered()
    {
        var (session, thread) = await NewThreadAsync(_server);
        _server.FakeChatClient.Clear();
        _server.FakeChatClient.EnqueueToolCall("Erase", "call_1", new Dictionary<string, object?>());
        _server.FakeChatClient.EnqueueTextResponse("erased it");
        var key = new ThreadKey(session, thread);
        var submitted = await _server.Remote.Streaming.SubmitInputAsync(session, thread, Say("erase it", agentId: Asker));
        submitted.Value!.Admission.Should().BeOfType<AgentAdmission.Started>();

        var request = (await PendingAsync(key)).Should().ContainSingle().Subject;
        var permission = request.Request.Should().BeOfType<PermissionRequestEvent>().Subject;

        var expected = await _server.InProcess.Streaming.GetThreadStateAsync(key);
        var remote = await _server.Remote.Streaming.GetThreadStateAsync(key);
        Parity.Same(expected, remote);
        remote.Value!.ActiveExecution.Should().NotBeNull();
        remote.Value.ActiveExecution!.AgentId.Should().Be(Asker);
        remote.Value.PendingRequests.Single().Thread.Should().Be(key);
        _server.RemoteOptions.EventComposition!.Codec.Serialize(remote.Value.PendingRequests.Single().Request)
            .Should().Be(_server.RemoteOptions.EventComposition.Codec.Serialize(permission));

        // Answering: parity for what cannot be answered, then the real answer through the remote service.
        var wrong = new PermissionResponseEvent("nobody", permission.SourceName, "allow_once");
        Parity.Same(
            await _server.InProcess.MiddlewareResponses.AnswerRequestAsync(session, thread, wrong),
            await _server.Remote.MiddlewareResponses.AnswerRequestAsync(session, thread, wrong));
        Parity.Same(
            await _server.InProcess.MiddlewareResponses.AnswerRequestAsync(session, "missing", wrong),
            await _server.Remote.MiddlewareResponses.AnswerRequestAsync(session, "missing", wrong));
        (await _server.Remote.MiddlewareResponses.AnswerRequestAsync(session, "missing", wrong)).ErrorCode
            .Should().Be("ThreadNotFound");
        (await _server.Remote.MiddlewareResponses.AnswerRequestAsync("missing", thread, wrong)).ErrorCode
            .Should().Be("SessionNotFound");

        var answer = new PermissionResponseEvent(permission.RequestId, permission.SourceName, "allow_once");
        var answered = await _server.Remote.MiddlewareResponses.AnswerRequestAsync(session, thread, answer);
        answered.Status.Should().Be(AgentServiceStatus.Success);
        answered.Value!.Status.Should().Be(AgentRespondStatus.Accepted);
        await _server.WaitForIdleAsync(session, thread);

        Parity.Same(
            await _server.InProcess.MiddlewareResponses.AnswerRequestAsync(session, thread, answer),
            await _server.Remote.MiddlewareResponses.AnswerRequestAsync(session, thread, answer),
            "answering twice");
        (await _server.Remote.MiddlewareResponses.AnswerRequestAsync(session, thread, answer)).Value!.Status
            .Should().Be(AgentRespondStatus.AlreadyResolved);
        Parity.Same(await _server.InProcess.Streaming.GetThreadStateAsync(key), await _server.Remote.Streaming.GetThreadStateAsync(key));
        (await _server.Remote.Streaming.GetThreadStateAsync(key)).Value!.PendingRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pending_question_is_read_back_and_answered()
    {
        var (session, thread) = await NewThreadAsync(_server);
        _server.FakeChatClient.Clear();
        _server.FakeChatClient.EnqueueToolCall("AskUser", "ask", new Dictionary<string, object?>
        {
            ["questions"] = System.Text.Json.JsonDocument.Parse("""[{"id":"env","text":"Which environment?"}]""").RootElement.Clone()
        });
        _server.FakeChatClient.EnqueueTextResponse("noted");
        var key = new ThreadKey(session, thread);
        var submitted = await _server.Remote.Streaming.SubmitInputAsync(
            session, thread, Say("ask me", agentId: Asker, runConfig: new AgentRunConfig { AllowUserQuestions = true }));
        submitted.Value!.Admission.Should().BeOfType<AgentAdmission.Started>();

        var pending = (await PendingAsync(key)).Should().ContainSingle().Subject;
        var question = pending.Request.Should().BeOfType<UserQuestionRequestEvent>().Subject;
        Parity.Same(await _server.InProcess.Streaming.GetThreadStateAsync(key), await _server.Remote.Streaming.GetThreadStateAsync(key));
        (await _server.Remote.Streaming.GetThreadStateAsync(key)).Value!.PendingRequests.Single().Request
            .Should().BeOfType<UserQuestionRequestEvent>().Which.Questions.Single().Text.Should().Be("Which environment?");

        var invalid = new QuestionResponseEvent(question.RequestId, question.SourceName, QuestionOutcome.Answered, [new("env", [])]);
        Parity.Same(
            await _server.InProcess.MiddlewareResponses.AnswerRequestAsync(session, thread, invalid),
            await _server.Remote.MiddlewareResponses.AnswerRequestAsync(session, thread, invalid),
            "an answer the question rejects");
        var answer = invalid with { Answers = [new("env", [], "staging")] };
        var answered = await _server.Remote.MiddlewareResponses.AnswerRequestAsync(session, thread, answer);
        answered.Value!.Status.Should().Be(AgentRespondStatus.Accepted);
        await _server.WaitForIdleAsync(session, thread);
    }

    private async Task<IReadOnlyList<PendingAgentRequestDto>> PendingAsync(ThreadKey key)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            var state = await _server.InProcess.Streaming.GetThreadStateAsync(key);
            if (state.Value!.PendingRequests.Count > 0)
                return state.Value.PendingRequests;
            await Task.Delay(20);
        }
        throw new TimeoutException("No request became pending.");
    }

    // --- context usage ---

    [Fact]
    public async Task Context_usage_matches_with_and_without_a_run_configuration()
    {
        var (session, thread) = await NewThreadAsync(_server);
        _server.FakeChatClient.Clear();
        _server.FakeChatClient.EnqueueTextResponse("some words to count");
        await RunTurnAsync(_server, _server.Remote, session, thread);

        Parity.Same(
            await _server.InProcess.Streaming.EstimateContextUsageAsync(session, thread, null),
            await _server.Remote.Streaming.EstimateContextUsageAsync(session, thread, null));
        var config = new AgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides { Chat = ChatClientConfigOverrides.FromDefinition(TestChatProviderComposition.Chat()) }
        };
        var remote = await _server.Remote.Streaming.EstimateContextUsageAsync(session, thread, config);
        Parity.Same(await _server.InProcess.Streaming.EstimateContextUsageAsync(session, thread, config), remote);
        remote.Value!.ThreadId.Should().Be(thread);
        foreach (var (s, t) in new[] { ("missing", "x"), (session, "missing") })
            Parity.Same(
                await _server.InProcess.Streaming.EstimateContextUsageAsync(s, t, null),
                await _server.Remote.Streaming.EstimateContextUsageAsync(s, t, null));
    }

    // --- falling behind ---

    [Fact]
    public async Task A_reader_that_falls_behind_resumes_from_its_cursor_without_loss_or_repeats()
    {
        var (session, thread) = await NewThreadAsync(_server);
        var key = new ThreadKey(session, thread);
        await using var observation = await ObserveAsync(_server.Remote, session, thread);
        await using var reader = observation.ReadAsync(ThreadSetReadStart.Live).GetAsyncEnumerator();
        var first = reader.MoveNextAsync().AsTask();
        await Task.Delay(300);
        _burst.Chunks = 6000;
        var headBefore = (await _server.InProcess.Streaming.GetThreadStateAsync(key)).Value!.ObservedCursor.SequenceNumber;

        // One turn ends while the reader reads; the next one streams a long reply the reader does not read.
        var run = await _server.Remote.Streaming.SubmitInputAsync(session, thread, Say("talk a lot", agentId: Fast));
        run.Value!.Admission.Should().BeOfType<AgentAdmission.Started>();
        (await first.WaitAsync(Wait)).Should().BeTrue();
        var seen = new List<ThreadSetDelivery> { reader.Current };
        await _server.WaitForIdleAsync(session, thread);

        var fellBehind = await Assert.ThrowsAsync<ThreadSetObservationFellBehindException>(async () =>
        {
            using var timeout = new CancellationTokenSource(Wait);
            while (await reader.MoveNextAsync().AsTask().WaitAsync(timeout.Token))
                seen.Add(reader.Current);
        });
        fellBehind.Cursor.Should().NotBe(ThreadSetCursor.Start);

        await using var resumed = await ObserveAsync(_server.Remote, session, thread);
        var rest = await ReadUntilAsync(resumed, ThreadSetReadStart.After(fellBehind.Cursor), IsFinished);

        await using var all = await ObserveAsync(_server.InProcess, session, thread);
        var journal = (await ReadUntilAsync(all, null, IsFinished)).Where(item => item.Delivery.Event.ThreadSequenceNumber > headBefore)
            .Select(item => item.Delivery.Event.ThreadSequenceNumber).ToList();
        var committed = seen.Concat(rest).Select(item => item.Delivery.Event)
            .Where(evt => evt.ThreadSequenceNumber > 0).Select(evt => evt.ThreadSequenceNumber).ToList();
        committed.Where(sequence => sequence <= fellBehind.Cursor[key].SequenceNumber).Should()
            .Equal(journal.Where(sequence => sequence <= fellBehind.Cursor[key].SequenceNumber).Where(committed.Contains));
        committed.Should().OnlyHaveUniqueItems("no committed event is read twice");
        journal.Except(committed).Should().BeEmpty("no committed event is lost");
    }

    private sealed class RefusingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post || !request.RequestUri!.AbsolutePath.EndsWith("/inputs", StringComparison.Ordinal))
                return await base.SendAsync(request, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    """{"title":"Validation failed","status":400,"code":"UnsupportedInput","errors":{"UnsupportedInput":["This runtime does not handle 'X' inputs."]}}""",
                    Encoding.UTF8, "application/problem+json")
            };
        }
    }

    /// <summary>A model that streams <see cref="Chunks"/> single-character chunks with no delay.</summary>
    private sealed class BurstChatClient : IChatClient
    {
        internal int Chunks { get; set; } = 10;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, new string('x', Chunks))));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            for (var index = 0; index < Chunks; index++)
                yield return new ChatResponseUpdate { Contents = [new TextContent((index % 10).ToString())] };
            yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ProviderClientExecutionIdentity)
                ? new ProviderClientExecutionIdentity
                {
                    ProviderKey = "test",
                    BackendKey = "local",
                    Family = ProviderClientFamily.Chat,
                    ModelName = "test-model",
                    OperationAdapterKey = "test/chat",
                    UsageSemanticsKey = "test",
                    SafeConfigurationFingerprint = "remote-test"
                }
                : null;

        public void Dispose()
        {
        }
    }
}
