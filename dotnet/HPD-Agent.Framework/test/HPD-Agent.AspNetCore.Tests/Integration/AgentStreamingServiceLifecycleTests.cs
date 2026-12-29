using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using HPD.Agent;
using HPD.Agent.ClientTools;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>
/// Integration tests for <see cref="AgentStreamingService.SubmitInputAsync"/> admission and dispatch,
/// driven through the HTTP input route (<c>POST /sessions/{sid}/threads/{tid}/inputs</c>)
/// against the runtime <c>AddHPDAgentRuntime</c> hosts.
/// </summary>
public sealed class AgentStreamingServiceLifecycleTests : IClassFixture<TestWebApplicationFactory>
{
    private static readonly AgentInputCodec InputCodec = new(ProviderComposition.Create([]));

    private readonly TestWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly HPDAgentHost _host;
    private readonly ISessionStore _store;

    public AgentStreamingServiceLifecycleTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _host = factory.Server.Services.GetRequiredService<HPDAgentHost>();
        _store = _host.Store;
    }

    [Fact]
    public async Task SubmitInputAsync_RecordsSelectedAgentAsExecutingAgent()
    {
        _factory.FakeChatClient.Clear();
        _factory.FakeChatClient.EnqueueTextResponse("done");
        const string selectedAgent = "selected-executor";
        await _host.Runtime.Agents.CreateAsync(selectedAgent, TestAgentDefinitions.Create(selectedAgent));
        var session = await CreateSessionAsync("sc1-session");

        var inputJson = InputCodec.Serialize(new UserMessagesInputEvent
        {
            AgentId = selectedAgent,
            Messages = [new ChatMessage(ChatRole.User, "hello")]
        });
        var submitted = await SubmitAgentInputAsync(session, inputJson);
        submitted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var submission = await submitted.Content.ReadFromJsonAsync<InputSubmissionDto>();
        var threadExecutionId = submission!.Admission.Should().BeOfType<AgentAdmission.Started>().Subject.ThreadExecutionId;

        var finished = await WaitUntilAsync(
            session,
            events => events.OfType<ThreadExecutionFinishedEvent>()
                .Any(evt => evt.ThreadExecutionId == threadExecutionId),
            TimeSpan.FromSeconds(15));

        var started = finished.OfType<ThreadExecutionStartedEvent>()
            .Single(evt => evt.ThreadExecutionId == threadExecutionId);
        started.AgentId.Should().Be(selectedAgent, "the selected (route) agent is recorded as the executing agent");

        var terminal = finished.OfType<ThreadExecutionFinishedEvent>()
            .Single(evt => evt.ThreadExecutionId == threadExecutionId);
        terminal.Outcome.Should().Be(ThreadExecutionOutcome.Succeeded);
        terminal.Error.Should().BeNull();

        (await WaitForInactiveExecutionAsync(session)).Should().BeTrue();
    }

    [Fact]
    public async Task SubmitInputAsync_MessageSentWhileTheTurnRuns_JoinsThatTurn()
    {
        _factory.FakeChatClient.Clear();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.FakeChatClient.EnqueueGatedTextResponse(release.Task, "first answer");
        _factory.FakeChatClient.EnqueueTextResponse("second answer");
        const string agentId = "test-agent";
        var session = await CreateSessionAsync("sc2-session");

        var first = await SubmitAgentInputAsync(session, InputCodec.Serialize(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "first")]
        }));
        var started = (await first.Content.ReadFromJsonAsync<InputSubmissionDto>())!.Admission
            .Should().BeOfType<AgentAdmission.Started>().Subject;
        await WaitUntilAsync(() => _factory.FakeChatClient.CapturedRequests.Count >= 1);

        var second = await SubmitAgentInputAsync(session, InputCodec.Serialize(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "joined")]
        }));
        second.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var joined = (await second.Content.ReadFromJsonAsync<InputSubmissionDto>())!.Admission
            .Should().BeOfType<AgentAdmission.Joined>().Subject;
        joined.ThreadExecutionId.Should().Be(started.ThreadExecutionId);

        release.SetResult();
        (await WaitForInactiveExecutionAsync(session)).Should().BeTrue();
        _factory.FakeChatClient.CapturedRequests.Should().HaveCount(2);
        _factory.FakeChatClient.CapturedRequests[1]
            .Should().Contain(message => message.Role == ChatRole.User && message.Text == "joined");
    }

    [Fact]
    public async Task SubmitInputAsync_RejectsMessageThatNamesAnExecution()
    {
        _factory.FakeChatClient.Clear();
        const string agentId = "test-agent";
        var session = await CreateSessionAsync("sc3-session");

        var submitted = await SubmitAgentInputAsync(session, InputCodec.Serialize(new UserMessagesInputEvent
        {
            ThreadExecutionId = "some-execution",
            Messages = [new ChatMessage(ChatRole.User, "hello")]
        }));

        submitted.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await submitted.Content.ReadAsStringAsync()).Should().Contain("ThreadExecutionIdNotAllowed");
    }

    [Fact]
    public async Task SubmitInputAsync_ClientToolResultForAnEndedOperationNamesNoExecution()
    {
        var session = await CreateSessionAsync("sc6-session");

        var submitted = await SubmitAgentInputAsync(session, InputCodec.Serialize(new ClientToolOperationOutcomeEvent
        {
            ClientOperationId = "ended",
            State = ClientToolOperationOutcomeState.Completed
        }));

        submitted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var submission = await submitted.Content.ReadFromJsonAsync<InputSubmissionDto>();
        submission!.Admission.Should().BeOfType<AgentAdmission.NoExecution>();
        submission.Result.Should().BeOfType<AgentInputResult.Control>()
            .Which.Disposition.Should().Be(AgentInputDisposition.NoActiveExecution);
        (await submitted.Content.ReadAsStringAsync()).Should().Contain("\"no_active_execution\"");
    }

    [Fact]
    public async Task SubmitInputAsync_ControlOnAMissingThreadIsNotFound()
    {
        var session = await CreateSessionAsync("sc7-session");

        var submitted = await _client.PostAsync(
            $"/sessions/{session.SessionId}/threads/missing/inputs",
            new StringContent(
                InputCodec.Serialize(new ClientToolOperationOutcomeEvent
                {
                    ClientOperationId = "x",
                    State = ClientToolOperationOutcomeState.Completed
                }),
                Encoding.UTF8,
                "application/json"));

        submitted.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SubmitInputAsync_MessageIsQueuedBehindAnExecutionItCannotJoin()
    {
        _factory.FakeChatClient.Clear();
        _factory.FakeChatClient.EnqueueTextResponse("after the other execution");
        const string agentId = "test-agent";
        var session = await CreateSessionAsync("sc4-session");

        // A lease taken directly on the controller is not a turn this runtime's agent can join.
        var held = await AcquireExecutionAsync(agentId, session);

        var submitted = await SubmitAgentInputAsync(session, InputCodec.Serialize(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "hello")]
        }));

        submitted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var submission = await submitted.Content.ReadFromJsonAsync<InputSubmissionDto>();
        submission!.Admission.Should().BeOfType<AgentAdmission.Queued>()
            .Which.ActiveThreadExecutionId.Should().Be(held.ThreadExecutionId);

        await ThreadExecutionControllerRegistry.For(_host.Store)
            .ReleaseAsync(held, new ThreadExecutionTerminalResult(ThreadExecutionOutcome.Succeeded));
        var thread = session;
        await WaitUntilAsync(() => StartedExecutionsAsync(thread).GetAwaiter().GetResult() == 2);
        await WaitUntilAsync(() => !IsExecutionActiveAsync(session).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task SubmitInputAsync_QueuedWorkRunsAfterTheActiveExecutionWhenTheRequestEnds()
    {
        _factory.FakeChatClient.Clear();
        const string agentId = "test-agent";
        var session = await CreateSessionAsync("sc4b-session");
        var held = await AcquireExecutionAsync(agentId, session);
        using var request = new CancellationTokenSource();

        var submitted = await _client.PostAsync(
            $"/sessions/{session.SessionId}/threads/{session.ThreadId}/inputs",
            new StringContent(InputCodec.Serialize(new CompactThreadInputEvent
            {
                Request = new ThreadCompactionRequest
                {
                    Compaction = new CompactionSpecification
                    {
                        Point = new CompactAtCurrentHead(),
                        Strategy = new SummarizingCompaction()
                    }
                }
            }), Encoding.UTF8, "application/json"),
            request.Token);

        submitted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await submitted.Content.ReadFromJsonAsync<InputSubmissionDto>())!.Admission
            .Should().BeOfType<AgentAdmission.Queued>()
            .Which.ActiveThreadExecutionId.Should().Be(held.ThreadExecutionId);
        // The client goes away; the runtime owns the work, not the request.
        await request.CancelAsync();

        await ThreadExecutionControllerRegistry.For(_host.Store)
            .ReleaseAsync(held, new ThreadExecutionTerminalResult(ThreadExecutionOutcome.Succeeded));
        var thread = session;
        await WaitUntilAsync(() => StartedExecutionsAsync(thread).GetAwaiter().GetResult() == 2);
        await WaitUntilAsync(() => !IsExecutionActiveAsync(session).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task SubmitInputAsync_AMessageNobodyAnswers_IsRefused()
    {
        var session = await CreateSessionAsync("sc-append-session");

        var refused = await SubmitAgentInputAsync(session, InputCodec.Serialize(new AppendUserMessageInputEvent
        {
            Message = new ChatMessage(ChatRole.User, "x")
        }));

        ((int)refused.StatusCode).Should().BeInRange(400, 499, await refused.Content.ReadAsStringAsync());
        (await _host.Store.CollectThreadEventsAsync(new ThreadKey(session.SessionId, session.ThreadId)))!
            .OfType<UserMessageEvent>().Should().BeEmpty();
    }

    [Fact]
    public async Task SubmitInputAsync_CancelNamingNoExecution_CancelsTheRunningTurnWithItsReason()
    {
        _factory.FakeChatClient.Clear();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.FakeChatClient.EnqueueGatedTextResponse(release.Task, "never read");
        var session = await CreateSessionAsync("sc8-session");

        var first = await SubmitAgentInputAsync(session, InputCodec.Serialize(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "long task")]
        }));
        var started = (await first.Content.ReadFromJsonAsync<InputSubmissionDto>())!.Admission
            .Should().BeOfType<AgentAdmission.Started>().Subject;
        await WaitUntilAsync(() => _factory.FakeChatClient.CapturedRequests.Count >= 1);

        var cancelled = await SubmitAgentInputAsync(session, InputCodec.Serialize(new CancelInputEvent
        {
            ClientInputId = "stop-1",
            Reason = "user pressed stop"
        }));

        cancelled.StatusCode.Should().Be(HttpStatusCode.Accepted, await cancelled.Content.ReadAsStringAsync());
        var submission = (await cancelled.Content.ReadFromJsonAsync<InputSubmissionDto>())!;
        submission.Admission.Should().BeOfType<AgentAdmission.NoExecution>();
        var control = submission.Result.Should().BeOfType<AgentInputResult.Control>().Subject;
        control.Disposition.Should().Be(AgentInputDisposition.Accepted);
        control.ThreadExecutionId.Should().Be(started.ThreadExecutionId);

        var events = await WaitUntilAsync(
            session,
            journal => journal.OfType<ThreadExecutionFinishedEvent>()
                .Any(evt => evt.ThreadExecutionId == started.ThreadExecutionId),
            TimeSpan.FromSeconds(15));
        events.OfType<ThreadExecutionFinishedEvent>()
            .Single(evt => evt.ThreadExecutionId == started.ThreadExecutionId)
            .Outcome.Should().Be(ThreadExecutionOutcome.Cancelled);
        events.OfType<MessageTurnErrorEvent>()
            .Should().Contain(evt => evt.Cancellation != null && evt.Cancellation.Reason == "user pressed stop");
        release.SetResult();
    }

    [Fact]
    public async Task SubmitInputAsync_CancelNamingAnExecutionAndAnOperation_IsABadRequest()
    {
        var session = await CreateSessionAsync("sc9-session");

        var submitted = await SubmitAgentInputAsync(session, InputCodec.Serialize(new CancelInputEvent
        {
            ThreadExecutionId = "execution",
            OperationId = "operation"
        }));

        submitted.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await submitted.Content.ReadAsStringAsync()).Should().Contain("CancelTargetAmbiguous");
    }

    private async Task<int> StartedExecutionsAsync(ThreadKey thread)
    {
        var count = 0;
        await foreach (var batch in _host.Store.ReadThreadEventsAsync(thread, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            count += batch.Events.OfType<ThreadExecutionStartedEvent>().Count();
        return count;
    }

    [Fact]
    public async Task ObserveThreadEvents_SubscribesBeforeRuntimeConstruction_AndReceivesLiveEventsOverSse()
    {
        _factory.FakeChatClient.Clear();
        const string agentId = "test-agent";
        const string marker = "probe-live-42";
        _factory.FakeChatClient.EnqueueStreamingResponse(marker);
        var session = await CreateSessionAsync("live-pre-runtime-session");

        // Precondition: the thread has no execution yet.
        (await IsExecutionActiveAsync(session)).Should().BeFalse();

        // Establish the live subscription BEFORE the runtime is constructed. Opening the SSE stream
        // installs the observed-event inbox (ObserveThreadEventsAsync -> CreateRuntimeEventInbox) but
        // never builds a runtime; the endpoint then drains the finite journal and parks on the inbox.
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observe = ReadThreadEventsUntilMarkerAsync(_client, session.SessionId, session.ThreadId, marker, connected);

        // Wait until the observation is live (inbox installed, journal replayed, stream attached).
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(15));

        // Now build the runtime by submitting input. Dispatch calls GetOrBuildAgentRuntimeAsync, which
        // bridges the runtime EventCoordinator to the persistent hub the pre-opened inbox is subscribed
        // to; the turn's live TextDelta is produced and forwarded to the pre-existing subscription.
        var inputJson = InputCodec.Serialize(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "produce a live delta")]
        });
        var submitted = await SubmitAgentInputAsync(session, inputJson);
        submitted.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var observed = await observe;
        observed.OfType<TextDeltaEvent>()
            .Should().Contain(evt => evt.Text.Contains(marker, StringComparison.Ordinal),
                "a TextDelta produced by the turn must be delivered to the SSE subscription opened before the runtime existed");
    }

    private Task<HttpResponseMessage> SubmitAgentInputAsync(ThreadKey thread, string json) =>
        _client.PostAsync(
            $"/sessions/{thread.SessionId}/threads/{thread.ThreadId}/inputs",
            new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task<IReadOnlyList<AgentEvent>> ReadThreadEventsUntilMarkerAsync(
        HttpClient client,
        string sessionId,
        string threadId,
        string marker,
        TaskCompletionSource connected)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/sessions/{sessionId}/threads/{threadId}/events?after=0");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellation.Token);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
        using var reader = new StreamReader(stream);
        var observed = new List<AgentEvent>();
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(cancellation.Token);
                if (line is null)
                    break;
                if (line.Equals(": connected", StringComparison.Ordinal))
                {
                    connected.TrySetResult();
                    continue;
                }
                if (!line.StartsWith("data: ", StringComparison.Ordinal))
                    continue;
                var evt = SseTestEventReader.DeserializeDeliveryEvent(line[6..]);
                observed.Add(evt);
                if (evt is TextDeltaEvent { Text: var text } && text.Contains(marker, StringComparison.Ordinal))
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // A short timeout is also used to inspect the finite replay currently available.
        }

        return observed;
    }

    private async Task<ThreadKey> CreateSessionAsync(string sessionId)
    {
        var response = await _client.PostAsJsonAsync("/sessions", new CreateSessionRequest(sessionId));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var session = await response.Content.ReadFromJsonAsync<SessionDto>();
        return new ThreadKey(sessionId, session!.FirstThreadId!);
    }

    private async Task<IReadOnlyList<AgentEvent>> WaitUntilAsync(
        ThreadKey thread,
        Func<IReadOnlyList<AgentEvent>, bool> completed,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var events = await _store.CollectThreadEventsAsync(thread);
            if (events is not null && completed(events))
                return events;
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("Condition was not satisfied before the test timeout.");
            await Task.Delay(20);
        }
    }

    private async Task<ThreadExecutionLease> AcquireExecutionAsync(string agentId, ThreadKey thread)
    {
        var agent = await _host.Runtime.GetAgentAsync(null);
        var acquired = await ThreadExecutionControllerRegistry.For(_host.Store).TryAcquireAsync(
            new ThreadExecutionStartRequest(thread, Guid.NewGuid().ToString("N"), agent));
        acquired.Acquired.Should().BeTrue();
        return acquired.Lease!;
    }

    private async Task<bool> IsExecutionActiveAsync(ThreadKey thread) =>
        (await ThreadExecutionControllerRegistry.For(_host.Store)
            .FindActiveAsync(thread)).IsActive;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("The condition was not met in time.");
            await Task.Delay(20);
        }
    }

    private async Task<bool> WaitForInactiveExecutionAsync(ThreadKey thread)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (await IsExecutionActiveAsync(thread))
        {
            if (DateTimeOffset.UtcNow >= deadline)
                return false;
            await Task.Delay(20);
        }
        return true;
    }
}
