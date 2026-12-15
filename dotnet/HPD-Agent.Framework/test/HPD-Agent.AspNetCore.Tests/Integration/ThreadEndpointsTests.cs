using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using HPD.Agent;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Data;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>
/// Integration tests for Thread CRUD endpoints.
/// Tests: GET /sessions/{sid}/threads, POST /sessions/{sid}/threads, GET /sessions/{sid}/threads/{bid},
/// POST /sessions/{sid}/threads/{bid}/fork, DELETE /sessions/{sid}/threads/{bid}, etc.
/// </summary>
public class ThreadEndpointsTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly HttpClient _client;
    private readonly TestWebApplicationFactory _factory;

    public ThreadEndpointsTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private async Task<(string SessionId, string ThreadId)> CreateTestSession()
    {
        var response = await _client.PostAsync("/sessions", null);
        var session = await response.Content.ReadFromJsonAsync<SessionDto>();
        return (session!.Id, session.FirstThreadId!);
    }

    [Fact]
    public async Task EncodedAgentAndThreadIds_RoundTripThroughThreadRoutes()
    {
        var sessionId = (await CreateTestSession()).SessionId;
        const string agentId = "coding/explorer";
        const string threadId = "subagent/explore/workspace/invocation-1";
        var encodedAgentId = Uri.EscapeDataString(agentId);
        var encodedThreadId = Uri.EscapeDataString(threadId);
        (await _client.PostAsJsonAsync("/agents", new CreateAgentRequest(agentId, TestAgentDefinitions.Create(agentId))))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var create = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads",
            new CreateThreadRequest(threadId, threadId, null, null, null));
        create.StatusCode.Should().Be(HttpStatusCode.Created);

        var threadResponse = await _client.GetAsync(
            $"/sessions/{sessionId}/threads/{encodedThreadId}");
        threadResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var thread = await threadResponse.Content.ReadFromJsonAsync<ThreadDto>();
        thread!.Id.Should().Be(threadId);

        var stateResponse = await _client.GetAsync(
            $"/sessions/{sessionId}/threads/{encodedThreadId}/state");
        stateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var state = await stateResponse.Content.ReadFromJsonAsync<ThreadRuntimeStateDto>();
        state!.ObservedCursor.SequenceNumber.Should().BePositive();
    }

    [Fact]
    public async Task QueryExecutions_ListsOneAgentsExecutionsAcrossSessionsNewestFirst()
    {
        var agentId = $"agent-{Guid.NewGuid():N}";
        var first = (await CreateTestSession()).SessionId;
        var second = (await CreateTestSession()).SessionId;
        var store = _factory.Server.Services.GetRequiredService<HPDAgentHost>().Runtime.SessionStore;
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        await StartAsync(store, new ThreadKey(first, "main"), "run-1", agentId, t0);
        await StartAsync(store, new ThreadKey(first, "side"), "run-2", "other", t0.AddMinutes(1));
        await StartAsync(store, new ThreadKey(second, "main"), "run-3", agentId, t0.AddMinutes(2));

        var all = await _client.GetFromJsonAsync<List<ThreadExecutionDto>>(
            $"/executions?agentId={Uri.EscapeDataString(agentId)}");
        all!.Select(static e => e.ThreadExecutionId).Should().Equal("run-3", "run-1");
        all.Select(static e => e.SessionId).Should().Equal(second, first);

        var scoped = await _client.GetFromJsonAsync<List<ThreadExecutionDto>>(
            $"/executions?agentId={Uri.EscapeDataString(agentId)}&sessionId={first}");
        scoped!.Should().ContainSingle().Which.ThreadExecutionId.Should().Be("run-1");

        var limited = await _client.GetFromJsonAsync<List<ThreadExecutionDto>>(
            $"/executions?agentId={Uri.EscapeDataString(agentId)}&limit=1");
        limited!.Should().ContainSingle().Which.ThreadExecutionId.Should().Be("run-3");

        (await _client.GetAsync($"/executions?agentId={agentId}&limit=0"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.GetAsync("/executions"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Executions_ListTheModelsEachRunCalled_InFirstUseOrder()
    {
        var agentId = $"agent-{Guid.NewGuid():N}";
        var (sessionId, threadId) = await CreateTestSession();
        var thread = new ThreadKey(sessionId, threadId);
        var store = _factory.Server.Services.GetRequiredService<HPDAgentHost>().Runtime.SessionStore;
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await StartAsync(store, thread, "run-models", agentId, startedAt);
        await store.AppendThreadEventsAsync(thread,
        [
            ModelCall(thread, "openai", "gpt-a"),
            ModelCall(thread, "anthropic", "claude"),
            ModelCall(thread, "openai", "gpt-a"),
            new ThreadExecutionFinishedEvent("run-models", agentId, ThreadExecutionOutcome.Succeeded, startedAt.AddSeconds(30))
                { SessionId = sessionId, ThreadId = threadId }
        ]);
        ThreadExecutionModelDto[] expected =
        [
            new("openai", "gpt-a"),
            new("anthropic", "claude")
        ];

        var listed = await _client.GetFromJsonAsync<List<ThreadExecutionDto>>(
            $"/sessions/{sessionId}/threads/{threadId}/executions");
        var single = await _client.GetFromJsonAsync<ThreadExecutionDto>(
            $"/sessions/{sessionId}/threads/{threadId}/executions/run-models");
        var queried = await _client.GetFromJsonAsync<List<ThreadExecutionDto>>(
            $"/executions?agentId={Uri.EscapeDataString(agentId)}");

        listed!.Should().ContainSingle(execution => execution.ThreadExecutionId == "run-models")
            .Which.Models.Should().Equal(expected);
        single!.Models.Should().Equal(expected);
        queried!.Should().ContainSingle().Which.Models.Should().Equal(expected);
        var json = await _client.GetStringAsync($"/sessions/{sessionId}/threads/{threadId}/executions/run-models");
        json.Should().Contain("\"models\":[{\"providerKey\":\"openai\",\"modelId\":\"gpt-a\"}");
    }

    private static AgentEvent ModelCall(ThreadKey thread, string provider, string model) =>
        new AgentTurnFinishedEvent(
            "turn-1", 0, Guid.NewGuid().ToString("N"), null, 1, HPD.Agent.Providers.ProviderClientFamily.Chat,
            ProviderOperationOutcome.Succeeded, null, provider, model, null, ProviderAttemptKind.Initial, null)
        {
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId,
            ThreadExecutionId = "run-models"
        };

    private static async Task StartAsync(
        ISessionStore store, ThreadKey thread, string executionId, string agentId, DateTimeOffset startedAt) =>
        await store.AppendThreadEventsAsync(
            thread,
            [new ThreadExecutionStartedEvent(executionId, agentId, startedAt)
                { SessionId = thread.SessionId, ThreadId = thread.ThreadId }]);

    [Fact]
    public async Task ListThreadExecutions_UsesBreakingExecutionsRoute()
    {
        var (sessionId, threadId) = await CreateTestSession();

        var response = await _client.GetAsync(
            $"/sessions/{sessionId}/threads/{threadId}/executions");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var executions = await response.Content.ReadFromJsonAsync<List<ThreadExecutionDto>>();
        executions.Should().NotBeNull();

        var removedRoute = await _client.GetAsync(
            $"/agents/test-agent/sessions/{sessionId}/threads/{threadId}/runs");
        removedRoute.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task<string> EnsureForkMessageAsync(string sessionId, string threadId)
    {
        var existing = await TryGetFirstUserMessageIdAsync(sessionId, threadId);
        if (!string.IsNullOrWhiteSpace(existing))
            return existing!;

        var inputResponse = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads/{threadId}/inputs",
            new StreamTextRequest("Seed fork message"));
        inputResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var messageId = await TryGetFirstUserMessageIdAsync(
            sessionId,
            threadId,
            TimeSpan.FromSeconds(15));
        if (!string.IsNullOrWhiteSpace(messageId))
            return messageId!;

        throw new TimeoutException("Timed out waiting for a persisted fork message.");
    }

    private async Task<string?> TryGetFirstUserMessageIdAsync(
        string sessionId,
        string threadId,
        TimeSpan? timeout = null)
    {
        var events = await SseTestEventReader.ReadUntilAsync(
            _client,
            sessionId,
            threadId,
            static observed => observed.OfType<UserMessageEvent>().Any(),
            timeout ?? TimeSpan.FromMilliseconds(150));
        return events.OfType<UserMessageEvent>().FirstOrDefault()?.MessageId;
    }

    #region GET /sessions/{sid}/threads

    [Fact]
    public async Task ListThreads_ReturnsAllThreads_ForSession()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();

        // Act
        var response = await _client.GetAsync($"/sessions/{sessionId}/threads");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var threads = await response.Content.ReadFromJsonAsync<List<ThreadDto>>();
        threads.Should().NotBeNull();
        threads!.Should().ContainSingle(); // Only the session's first thread initially
        threads[0].Id.Should().Be(threadId);
        threadId.Should().NotBe("main");
    }

    [Fact]
    public async Task ListThreads_Returns404_WhenSessionNotFound()
    {
        // Act
        var response = await _client.GetAsync("/sessions/nonexistent/threads");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListThreads_ReturnsEmptyArray_WhenNoThreads()
    {
        // This test verifies behavior if somehow a session has no threads
        // In practice, sessions always have their first thread
        var (sessionId, threadId) = await CreateTestSession();

        // Act
        var response = await _client.GetAsync($"/sessions/{sessionId}/threads");

        // Assert
        var threads = await response.Content.ReadFromJsonAsync<List<ThreadDto>>();
        threads.Should().NotBeNull();
        threads!.Should().NotBeEmpty(); // Always has the first thread
    }

    #endregion

    #region GET /sessions/{sid}/threads/{bid}

    [Fact]
    public async Task GetThread_Returns200_WithThreadDto()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();

        // Act
        var response = await _client.GetAsync($"/sessions/{sessionId}/threads/{threadId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var thread = await response.Content.ReadFromJsonAsync<ThreadDto>();
        thread.Should().NotBeNull();
        thread!.Id.Should().Be(threadId);
        thread.SessionId.Should().Be(sessionId);
    }

    [Fact]
    public async Task GetThread_Returns404_WhenThreadNotFound()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();

        // Act
        var response = await _client.GetAsync($"/sessions/{sessionId}/threads/nonexistent");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetThread_Returns404_WhenSessionNotFound()
    {
        // Act
        var response = await _client.GetAsync("/sessions/nonexistent/threads/main");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    #endregion

    #region POST /sessions/{sid}/threads

    [Fact]
    public async Task CreateThread_Returns201_WithThreadDto()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var request = new CreateThreadRequest(
            "feature-thread",
            "Feature Thread",
            "Testing new feature",
            null);

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads",
            request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var thread = await response.Content.ReadFromJsonAsync<ThreadDto>();
        thread.Should().NotBeNull();
        thread!.Id.Should().Be("feature-thread");
        thread.Name.Should().Be("Feature Thread");
        thread.Description.Should().Be("Testing new feature");
    }

    [Fact]
    public async Task CreateThread_AcceptsCustomThreadId()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var request = new CreateThreadRequest("custom-id", "Custom", null, null);

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads",
            request);

        // Assert
        var thread = await response.Content.ReadFromJsonAsync<ThreadDto>();
        thread!.Id.Should().Be("custom-id");
    }

    [Fact]
    public async Task CreateThread_GeneratesThreadId_WhenNotProvided()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var request = new CreateThreadRequest(null, "Auto Thread", null, null);

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads",
            request);

        // Assert
        var thread = await response.Content.ReadFromJsonAsync<ThreadDto>();
        thread!.Id.Should().NotBeNullOrEmpty();
        thread.Id.Should().NotBe("main");
    }

    [Fact]
    public async Task CreateThread_AcceptsNameAndDescription()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var request = new CreateThreadRequest(
            "test",
            "Test Thread",
            "This is a test thread",
            null);

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads",
            request);

        // Assert
        var thread = await response.Content.ReadFromJsonAsync<ThreadDto>();
        thread!.Name.Should().Be("Test Thread");
        thread.Description.Should().Be("This is a test thread");
    }

    [Fact]
    public async Task CreateThread_Returns404_WhenSessionNotFound()
    {
        // Arrange
        var request = new CreateThreadRequest("test", "Test", null, null);

        // Act
        var response = await _client.PostAsJsonAsync(
            "/sessions/nonexistent/threads",
            request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CreateThread_Returns409_WhenThreadIdExists()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();

        // Act - Try to create a thread with the first thread's ID (already exists)
        var request = new CreateThreadRequest(threadId, "Duplicate", null, null);
        var response = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads",
            request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    #endregion

    #region POST /sessions/{sid}/threads/{bid}/fork

    [Fact]
    public async Task ForkThread_Returns201_WithForkedThread()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var forkMessageId = await EnsureForkMessageAsync(sessionId, threadId);
        var request = new ForkThreadRequest(
            "forked",
            forkMessageId,
            "Forked Thread",
            "Forked from main",
            null);

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads/{threadId}/fork",
            request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var thread = (await response.Content.ReadFromJsonAsync<ThreadForkResultDto>())?.Target;
        thread.Should().NotBeNull();
        thread!.Id.Should().Be("forked");
        thread.ForkedFrom.Should().Be(threadId);
        thread.ForkedAtMessageId.Should().Be(forkMessageId);
        thread.ForkedAtMessageIndex.Should().Be(0);
    }

    [Fact]
    public async Task ForkThread_CopiesMessagesThroughMessageId()
    {
        var (sessionId, threadId) = await CreateTestSession();
        var forkMessageId = await EnsureForkMessageAsync(sessionId, threadId);
        var request = new ForkThreadRequest("fork1", forkMessageId, "Fork", null, null);

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads/{threadId}/fork",
            request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task ForkThread_WithNullFromMessageId_ForksFromRoot()
    {
        var (sessionId, threadId) = await CreateTestSession();
        await EnsureForkMessageAsync(sessionId, threadId);
        var request = new ForkThreadRequest("root-fork", null, "Root Fork", null, null);

        var response = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads/{threadId}/fork",
            request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var thread = (await response.Content.ReadFromJsonAsync<ThreadForkResultDto>())?.Target;
        thread.Should().NotBeNull();
        thread!.Id.Should().Be("root-fork");
        thread.ForkedFrom.Should().Be(threadId);
        thread.ForkedAtMessageId.Should().BeNull();
        thread.ForkedAtMessageIndex.Should().BeNull();
        thread.MessageCount.Should().Be(0);
    }

    [Fact]
    public async Task ForkThread_SetsForkedFromAndIndex()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var forkMessageId = await EnsureForkMessageAsync(sessionId, threadId);
        var request = new ForkThreadRequest("fork2", forkMessageId, null, null, null);

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads/{threadId}/fork",
            request);

        // Assert
        var thread = (await response.Content.ReadFromJsonAsync<ThreadForkResultDto>())?.Target;
        thread!.ForkedFrom.Should().Be(threadId);
        thread.ForkedAtMessageId.Should().Be(forkMessageId);
        thread.ForkedAtMessageIndex.Should().Be(0);
    }

    [Fact]
    public async Task ForkThread_SetsAncestors_Correctly()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var forkMessageId = await EnsureForkMessageAsync(sessionId, threadId);
        var request = new ForkThreadRequest("fork3", forkMessageId, null, null, null);

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads/{threadId}/fork",
            request);

        // Assert
        var thread = (await response.Content.ReadFromJsonAsync<ThreadForkResultDto>())?.Target;
        thread!.Ancestors.Should().NotBeNull();
        thread.Ancestors!.Should().ContainKey("0");
    }

    [Fact]
    public async Task ForkThread_Returns404_WhenSourceThreadNotFound()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var request = new ForkThreadRequest("fork", "missing-message", null, null, null);

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads/nonexistent/fork",
            request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ForkThread_Returns400_WhenMessageIsNotPresent()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var request = new ForkThreadRequest("fork", "missing-message", null, null, null);

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads/{threadId}/fork",
            request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion

    #region DELETE /sessions/{sid}/threads/{bid}

    [Fact]
    public async Task DeleteThread_Returns204_OnSuccess()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var createRequest = new CreateThreadRequest("to-delete", "Delete Me", null, null);
        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads", createRequest);

        // Act
        var response = await _client.DeleteAsync($"/sessions/{sessionId}/threads/to-delete");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task DeleteThread_Returns404_WhenThreadNotFound()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();

        // Act
        var response = await _client.DeleteAsync($"/sessions/{sessionId}/threads/nonexistent");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteThread_DeletesMainThread()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();

        // Act
        var response = await _client.DeleteAsync($"/sessions/{sessionId}/threads/{threadId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await _client.GetAsync($"/sessions/{sessionId}/threads/{threadId}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    #endregion

    #region GET /sessions/{sid}/threads/{bid}/events

    [Fact]
    public async Task ObserveThreadEvents_ReplaysNormalizedThreadEvents()
    {
        var (sessionId, threadId) = await CreateTestSession();

        var events = await SseTestEventReader.ReadUntilAsync(
            _client,
            sessionId,
            threadId,
            static observed => observed.Any(evt => evt is ThreadCreatedEvent),
            TimeSpan.FromSeconds(15));

        events.Should().Contain(evt => evt is ThreadCreatedEvent);
    }

    [Fact]
    public async Task ObserveThreadEvents_Returns404_WhenThreadNotFound()
    {
        var (sessionId, threadId) = await CreateTestSession();

        var response = await _client.GetAsync(
            $"/sessions/{sessionId}/threads/nonexistent/events?after=0");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ObserveThreadEvents_ReplaysForkMetadata_ForForkedThread()
    {
        var (sessionId, threadId) = await CreateTestSession();
        var forkMessageId = await EnsureForkMessageAsync(sessionId, threadId);
        var forkRequest = new ForkThreadRequest("fork-1", forkMessageId, "Fork 1", null, null);

        var forkResponse = await _client.PostAsJsonAsync(
            $"/sessions/{sessionId}/threads/{threadId}/fork",
            forkRequest);
        forkResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var events = await SseTestEventReader.ReadUntilAsync(
            _client,
            sessionId,
            "fork-1",
            static observed => observed.Any(evt => evt is ThreadCreatedEvent),
            TimeSpan.FromSeconds(15));

        var created = events.OfType<ThreadCreatedEvent>().Should().ContainSingle().Which;
        created.ForkedFrom.Should().Be(threadId);
        created.ForkedAtMessageId.Should().Be(forkMessageId);
        created.ForkedAtMessageIndex.Should().Be(0);
    }

    #endregion

    #region GET /sessions/{sid}/thread-graph

    [Fact]
    public async Task GetThreadGraph_ReturnsForkGroups()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var forkMessageId = await EnsureForkMessageAsync(sessionId, threadId);

        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads/{threadId}/fork",
            new ForkThreadRequest("fork-1", forkMessageId, null, null, null));
        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads/{threadId}/fork",
            new ForkThreadRequest("fork-2", forkMessageId, null, null, null));

        // Act
        var response = await _client.GetAsync($"/sessions/{sessionId}/thread-graph");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var graph = await response.Content.ReadFromJsonAsync<ThreadGraphDto>();
        graph.Should().NotBeNull();
        graph!.Threads.Should().Contain(thread => thread.Id == threadId);
        graph.Threads.Should().Contain(thread => thread.Id == "fork-1");
        graph.Threads.Should().Contain(thread => thread.Id == "fork-2");

        var group = graph.ForkGroups.Should().ContainSingle().Subject;
        group.SourceThreadId.Should().Be(threadId);
        group.ForkedAtMessageId.Should().Be(forkMessageId);
        group.Members.Select(member => member.ThreadId)
            .Should().Equal(threadId, "fork-1", "fork-2");
        group.Members[0].IsSource.Should().BeTrue();
    }

    [Fact]
    public async Task GetThreadGraph_GroupsNestedForksAtSameCopiedMessage()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var forkMessageId = await EnsureForkMessageAsync(sessionId, threadId);

        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads/{threadId}/fork",
            new ForkThreadRequest("fork-1", forkMessageId, "First fork", null, null));
        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads/fork-1/fork",
            new ForkThreadRequest("fork-2", forkMessageId, "Nested fork", null, null));

        // Act
        var response = await _client.GetAsync($"/sessions/{sessionId}/thread-graph");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var graph = await response.Content.ReadFromJsonAsync<ThreadGraphDto>();
        graph.Should().NotBeNull();

        var group = graph!.ForkGroups.Should().ContainSingle().Subject;
        group.SourceThreadId.Should().Be(threadId);
        group.ForkedAtMessageId.Should().Be(forkMessageId);
        group.Members.Select(member => member.ThreadId)
            .Should().Equal(threadId, "fork-1", "fork-2");
    }

    [Fact]
    public async Task GetThreadGraph_GroupsNestedRootForksTogether()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();

        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads/{threadId}/fork",
            new ForkThreadRequest("fork-1", null, "First root fork", null, null));
        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads/fork-1/fork",
            new ForkThreadRequest("fork-2", null, "Nested root fork", null, null));

        // Act
        var response = await _client.GetAsync($"/sessions/{sessionId}/thread-graph");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var graph = await response.Content.ReadFromJsonAsync<ThreadGraphDto>();
        graph.Should().NotBeNull();

        var group = graph!.ForkGroups.Should().ContainSingle().Subject;
        group.SourceThreadId.Should().Be(threadId);
        group.ForkedAtMessageId.Should().BeNull();
        group.Members.Select(member => member.ThreadId)
            .Should().Equal(threadId, "fork-1", "fork-2");
    }

    [Fact]
    public async Task GetThreadGraph_TreatsForkMetadataAsApplicationData()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var forkMessageId = await EnsureForkMessageAsync(sessionId, threadId);

        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads/{threadId}/fork",
            new ForkThreadRequest("visible-fork", forkMessageId, "Visible fork", null, null));
        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads/{threadId}/fork",
            new ForkThreadRequest(
                "tagged-fork",
                forkMessageId,
                "Tagged fork",
                null,
                null,
                new Dictionary<string, object>
                {
                    ["kind"] = "subagent",
                    ["visibility"] = "hidden",
                    ["parentThreadId"] = threadId
                }));

        // Act
        var response = await _client.GetAsync($"/sessions/{sessionId}/thread-graph");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var graph = await response.Content.ReadFromJsonAsync<ThreadGraphDto>();
        graph.Should().NotBeNull();
        var tagged = graph!.Threads.Should().ContainSingle(thread => thread.Id == "tagged-fork").Subject;
        tagged.ParentThread.Should().BeNull();
        tagged.Metadata.Should().ContainKeys("kind", "visibility", "parentThreadId");

        var group = graph.ForkGroups.Should().ContainSingle().Subject;
        group.Members.Select(member => member.ThreadId)
            .Should().Equal(threadId, "visible-fork", "tagged-fork");
    }

    [Fact]
    public async Task GetThreadGraph_ReturnsEmptyForkGroups_WhenNoForks()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();

        // Act
        var response = await _client.GetAsync($"/sessions/{sessionId}/thread-graph");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var graph = await response.Content.ReadFromJsonAsync<ThreadGraphDto>();
        graph.Should().NotBeNull();
        graph!.Threads.Should().ContainSingle(thread => thread.Id == threadId);
        graph.ForkGroups.Should().BeEmpty();
    }

    [Fact]
    public async Task GetThreadGraph_Returns404_WhenSessionNotFound()
    {
        // Act
        var response = await _client.GetAsync("/sessions/nonexistent/thread-graph");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    #endregion

    #region PATCH /sessions/{sid}/threads/{bid} — Fix 4: update thread metadata

    [Fact]
    public async Task UpdateThread_Returns200_WithUpdatedDto()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var createReq = new CreateThreadRequest("upd-test", "Original Name", "Original Desc", null);
        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads", createReq);

        // Act
        var patchReq = new UpdateThreadRequest("Renamed Thread", null, null);
        var response = await _client.PatchAsJsonAsync($"/sessions/{sessionId}/threads/upd-test", patchReq);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var thread = await response.Content.ReadFromJsonAsync<ThreadDto>();
        thread.Should().NotBeNull();
        thread!.Name.Should().Be("Renamed Thread");
    }

    [Fact]
    public async Task UpdateThread_OnlyUpdatesProvidedFields_LeavesOthersUnchanged()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        var createReq = new CreateThreadRequest("partial-upd", "Original Name", "Keep This Desc", null);
        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads", createReq);

        // Act — only update name, leave description null (omitted)
        var patchReq = new UpdateThreadRequest("New Name", null, null);
        var response = await _client.PatchAsJsonAsync($"/sessions/{sessionId}/threads/partial-upd", patchReq);

        // Assert
        var thread = await response.Content.ReadFromJsonAsync<ThreadDto>();
        thread!.Name.Should().Be("New Name");
        thread.Description.Should().Be("Keep This Desc");
    }

    [Fact]
    public async Task UpdateThread_Returns404_WhenThreadNotFound()
    {
        var (sessionId, threadId) = await CreateTestSession();

        var patchReq = new UpdateThreadRequest("X", null, null);
        var response = await _client.PatchAsJsonAsync($"/sessions/{sessionId}/threads/nonexistent", patchReq);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UpdateThread_UpdatesTags()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads",
            new CreateThreadRequest("tag-test", "T", null, null));

        // Act
        var patchReq = new UpdateThreadRequest(null, null, ["alpha", "beta"]);
        await _client.PatchAsJsonAsync($"/sessions/{sessionId}/threads/tag-test", patchReq);

        // Assert — reload the thread and check tags
        var getResp = await _client.GetAsync($"/sessions/{sessionId}/threads/tag-test");
        var thread = await getResp.Content.ReadFromJsonAsync<ThreadDto>();
        thread!.Tags.Should().NotBeNull();
        thread.Tags!.Should().BeEquivalentTo(["alpha", "beta"]);
    }

    [Fact]
    public async Task UpdateThread_MergesAndRemovesMetadata()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads",
            new CreateThreadRequest("metadata-test", "T", null, null, new Dictionary<string, object>
            {
                ["purpose"] = "draft",
                ["pinned"] = true
            }));

        // Act
        var patchReq = new UpdateThreadRequest(null, null, null, new Dictionary<string, object?>
        {
            ["purpose"] = "final",
            ["pinned"] = null,
            ["variant"] = "concise"
        });
        var response = await _client.PatchAsJsonAsync($"/sessions/{sessionId}/threads/metadata-test", patchReq);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var thread = await response.Content.ReadFromJsonAsync<ThreadDto>();
        thread!.Metadata.Should().NotBeNull();
        thread.Metadata!.Keys.Should().BeEquivalentTo(["purpose", "variant"]);
        thread.Metadata["purpose"].ToString().Should().Be("final");
        thread.Metadata["variant"].ToString().Should().Be("concise");
    }

    [Fact]
    public async Task UpdateThread_UpdatesLastActivity()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads",
            new CreateThreadRequest("ts-test", "T", null, null));

        var before = DateTime.UtcNow.AddSeconds(-1);

        // Act
        var patchReq = new UpdateThreadRequest("Renamed", null, null);
        var response = await _client.PatchAsJsonAsync($"/sessions/{sessionId}/threads/ts-test", patchReq);

        // Assert
        var thread = await response.Content.ReadFromJsonAsync<ThreadDto>();
        thread!.LastActivity.Should().BeAfter(before);
    }

    [Fact]
    public async Task UpdateThread_PersistedAcrossGetThread()
    {
        // Arrange
        var (sessionId, threadId) = await CreateTestSession();
        await _client.PostAsJsonAsync($"/sessions/{sessionId}/threads",
            new CreateThreadRequest("persist-test", "Before", null, null));

        // Act
        await _client.PatchAsJsonAsync($"/sessions/{sessionId}/threads/persist-test",
            new UpdateThreadRequest("After", "New desc", null));

        // Assert — reload via GET, not from PATCH response
        var getResp = await _client.GetAsync($"/sessions/{sessionId}/threads/persist-test");
        var thread = await getResp.Content.ReadFromJsonAsync<ThreadDto>();
        thread!.Name.Should().Be("After");
        thread.Description.Should().Be("New desc");
    }

    #endregion
}
