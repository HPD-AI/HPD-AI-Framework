using FluentAssertions;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Tests.Lifecycle;

public class AgentThreadServiceTests : IDisposable
{
    private readonly InMemorySessionStore _store = new(HPD.Agent.Serialization.CoreAgentEventComposition.Instance.Codec);
    private readonly HPDAgentHost _host;
    private readonly AgentSessionService _sessions;
    private readonly AgentThreadService _threads;

    public AgentThreadServiceTests()
    {
        _host = HPD.Agent.Hosting.Tests.Infrastructure.TestHosting.Create(_store, agentId: "agent-1");
        _sessions = new AgentSessionService(_host);
        _threads = new AgentThreadService(_host);
    }

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    [Fact]
    public async Task CreateSession_CreatesItsFirstThread()
    {
        var session = await _sessions.CreateSessionAsync(new CreateSessionRequest("s1", new() { ["user"] = "u-1" }));

        session.Metadata.Should().ContainKey("user");
        session.FirstThreadId.Should().NotBeNullOrWhiteSpace().And.NotBe("main");
        var threads = await _store.CollectThreadDescriptorsAsync("s1");
        threads.Should().ContainSingle().Which.Key.ThreadId.Should().Be(session.FirstThreadId);
        (await _store.GetThreadAsync(new ThreadKey("s1", session.FirstThreadId!))).Should().NotBeNull();
    }

    [Fact]
    public async Task CreateThread_ReturnsConflictForATakenIdAndNotFoundForAMissingSession()
    {
        await _sessions.CreateSessionAsync(new CreateSessionRequest("s1"));

        var created = await _threads.CreateThreadAsync("s1", new CreateThreadRequest("side", "Side", "notes", ["draft"]));
        created.Status.Should().Be(AgentServiceStatus.Success);
        created.Value!.Name.Should().Be("Side");
        created.Value.Description.Should().Be("notes");

        (await _threads.CreateThreadAsync("s1", new CreateThreadRequest("side", null, null, null)))
            .Status.Should().Be(AgentServiceStatus.Conflict);
        (await _threads.CreateThreadAsync("missing", new CreateThreadRequest("side", null, null, null)))
            .Status.Should().Be(AgentServiceStatus.NotFound);
    }

    [Fact]
    public async Task Fork_NamesTheTargetInTheForkItself()
    {
        var session = await _sessions.CreateSessionAsync(new CreateSessionRequest("s1"));

        var result = await _threads.ForkThreadAsync(
            "s1",
            session.FirstThreadId!,
            new ForkThreadRequest("alt", null, "Alternative", "Another plan", ["idea"]));

        result.Status.Should().Be(AgentServiceStatus.Success);
        result.Value!.Target.Name.Should().Be("Alternative");
        result.Value.Target.Description.Should().Be("Another plan");
        result.Value.Target.Tags.Should().Equal("idea");

        var events = new List<AgentEvent>();
        await foreach (var batch in _store.ReadThreadEventsAsync(
                           new ThreadKey("s1", "alt"), new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            events.AddRange(batch.Events);
        events.Should().NotContain(evt => evt is ThreadUpdatedEvent);
    }
}
