using FluentAssertions;
using HPD.Agent;
using HPD.Agent.Hosting.Tests;
using HPD.Agent.Hosting.Tests.Infrastructure;
using HPD.Agent.Providers;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Tests.Lifecycle;

public class AgentMiddlewareResponseServiceTests : IAsyncLifetime
{
    private readonly InMemorySessionStore _sessionStore = new(HPD.Agent.Serialization.CoreAgentEventComposition.Instance.Codec);
    private readonly InMemoryAgentStore _agentStore = new();
    private readonly HPDAgentHost _host;
    private readonly AgentMiddlewareResponseService _service;

    public AgentMiddlewareResponseServiceTests()
    {
        _host = TestHosting.Create(_sessionStore, _agentStore, "agent-1");
        _service = new AgentMiddlewareResponseService(_host);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task AnswerRequestAsync_WithoutDurableRequest_ReturnsTypedNotFound()
    {
        var (sessionId, threadId) = await _host.CreateSessionAsync("session-1");
        var stored = await _host.CreateDefinitionAsync(MakeConfig("agent-1"));
        await _host.Agent.RuntimeCatalog!.GetOrBuildAsync(stored.Id, CancellationToken.None);

        var result = await _service.AnswerRequestAsync(
            stored.Id,
            sessionId,
            threadId,
            new PermissionResponseEvent("permission-1", "test", "allow_once"));

        result.Status.Should().Be(AgentServiceStatus.Success);
        result.Value!.Status.Should().Be(AgentRespondStatus.NotFound);
    }

    [Fact]
    public async Task AnswerRequestAsync_TargetsThreadRuntime_WhenBuilt()
    {
        var (sessionId, threadId) = await _host.CreateSessionAsync("session-1");
        var stored = await _host.CreateDefinitionAsync(MakeConfig("agent-1"));
        await _host.Agent.RuntimeCatalog!.GetOrBuildAsync(stored.Id, CancellationToken.None);

        var result = await _service.AnswerRequestAsync(
            stored.Id,
            sessionId,
            threadId,
            new PermissionResponseEvent("permission-1", "test", "allow_once"));

        result.Status.Should().Be(AgentServiceStatus.Success);
        result.Value!.Status.Should().Be(AgentRespondStatus.NotFound);
    }

    [Fact]
    public async Task AnswerRequestAsync_CommitsCanonicalResponseBeforeReleasingWaiter()
    {
        var (sessionId, threadId) = await _host.CreateSessionAsync("session-1");
        var stored = await _host.CreateDefinitionAsync(MakeConfig("agent-1"));
        var runtime = await _host.Agent.RuntimeCatalog!.GetOrBuildAsync(stored.Id, CancellationToken.None);
        var request = new PermissionRequestEvent(
            "permission-1",
            "call-1",
            "test",
            HPD.Agent.Permissions.PermissionDomains.ToolExecution,
            null,
            null,
            null,
            null,
            null,
            [
                new HPD.Agent.Permissions.PermissionChoice(
                    "allow_once",
                    "Allow once",
                    HPD.Agent.Permissions.PermissionDecisionKind.Allow)
            ])
        {
            SessionId = sessionId,
            ThreadId = threadId
        };
        var key = new ThreadKey(sessionId, threadId);
        var before = (await _sessionStore.CollectThreadEventsAsync(key))!.Count;
        var handle = runtime.EventCoordinator.RegisterRequest<PermissionRequestEvent, PermissionResponseEvent>(request);

        var result = await _service.AnswerRequestAsync(
            stored.Id,
            sessionId,
            threadId,
            new PermissionResponseEvent("permission-1", "test", "allow_once"));

        result.Status.Should().Be(AgentServiceStatus.Success);
        result.Value!.Status.Should().Be(AgentRespondStatus.Accepted);
        var completed = (PermissionResponseEvent)await handle.Response;
        completed.ThreadSequenceNumber.Should().Be(before + 1);
        completed.SessionId.Should().Be(sessionId);
        completed.ThreadId.Should().Be(threadId);

        var replay = await runtime.Runtime.SessionStore!.CollectThreadEventsAsync(key);
        replay.Should().HaveCount(before + 1);
        replay![^1].Should().Be(completed);
    }

    private static AgentConfig MakeConfig(string name) => new()
    {
        Name = name,
        MaxAgenticIterations = 5,
        Clients = new AgentClientsConfig
        {
            Chat = new ChatClientConfig
            {
                Provider = TestAgentFactory.TestSelection(),
                ModelName = "test-model"
            }
        }
    };
}
