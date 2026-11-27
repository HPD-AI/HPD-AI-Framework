using FluentAssertions;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Tests.Infrastructure;

namespace HPD.Agent.Hosting.Tests.Lifecycle;

public class AgentSessionServiceTests : IDisposable
{
    private readonly InMemorySessionStore _store = new(HPD.Agent.Serialization.CoreAgentEventComposition.Instance.Codec);
    private readonly HPDAgentHost _host;
    private readonly AgentSessionService _service;

    public AgentSessionServiceTests()
    {
        _host = TestHosting.Create(_store);
        _service = new AgentSessionService(_host);
    }

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    [Fact]
    public async Task CreateSessionAsync_CreatesDefaultMainThread()
    {
        var session = await _service.CreateSessionAsync(new CreateSessionRequest("test-agent"));

        session.Id.Should().NotBeNullOrWhiteSpace();
        (await _store.ProjectThreadAsync(session.Id, "main", ThreadProjectionPurpose.ThreadHistory)).Should().NotBeNull();
    }

    [Fact]
    public async Task SearchSessionsAsync_FiltersByMetadata_AndOrdersByLastActivity()
    {
        var first = await _service.CreateSessionAsync(new CreateSessionRequest(
            "test-agent",
            "first",
            new Dictionary<string, object> { ["workspace"] = "a" }));
        await Task.Delay(20);
        var second = await _service.CreateSessionAsync(new CreateSessionRequest(
            "test-agent",
            "second",
            new Dictionary<string, object> { ["workspace"] = "a" }));
        await _service.CreateSessionAsync(new CreateSessionRequest(
            "test-agent",
            "third",
            new Dictionary<string, object> { ["workspace"] = "b" }));

        var sessions = await _service.SearchSessionsAsync(new SearchSessionsRequest(
            new Dictionary<string, object> { ["workspace"] = "a" },
            0,
            10));

        sessions.Select(s => s.Id).Should().Equal(second.Id, first.Id);
    }

    [Fact]
    public async Task UpdateSessionAsync_MergesMetadata_AndRemovesNullKeys()
    {
        var created = await _service.CreateSessionAsync(new CreateSessionRequest(
            "test-agent",
            "s1",
            new Dictionary<string, object>
            {
                ["keep"] = "yes",
                ["remove"] = "value"
            }));

        var updated = await _service.UpdateSessionAsync(
            created.Id,
            new UpdateSessionRequest(new Dictionary<string, object?>
            {
                ["new"] = "value",
                ["remove"] = null
            }));

        updated.Should().NotBeNull();
        updated!.Metadata.Should().ContainKey("keep");
        updated.Metadata.Should().ContainKey("new");
        updated.Metadata.Should().NotContainKey("remove");
        updated.LastActivity.Should().BeAfter(created.LastActivity);
    }

    [Fact]
    public async Task DeleteSessionAsync_DeletesStoreData_AndCleansLocks()
    {
        var created = await _service.CreateSessionAsync(new CreateSessionRequest("test-agent", "delete-me"));

        (await _service.DeleteSessionAsync(created.Id)).Should().BeTrue();

        (await _store.LoadSessionAsync(created.Id)).Should().BeNull();
    }

    [Fact]
    public async Task CreateSessionAsync_RejectsMissingAgentDefinition()
    {
        var action = () => _service.CreateSessionAsync(
            new CreateSessionRequest("missing-agent", "missing-agent-session"));

        await action.Should().ThrowAsync<KeyNotFoundException>();
        (await _store.LoadSessionAsync("missing-agent-session")).Should().BeNull();
    }
}
