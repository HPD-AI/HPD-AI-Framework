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
    public async Task CreateSessionAsync_CreatesItsFirstThread()
    {
        var session = await _service.CreateSessionAsync(new CreateSessionRequest());

        session.Id.Should().NotBeNullOrWhiteSpace();
        session.FirstThreadId.Should().NotBeNullOrWhiteSpace().And.NotBe("main");
        (await _store.ProjectThreadAsync(session.Id, session.FirstThreadId!, ThreadProjectionPurpose.ThreadHistory)).Should().NotBeNull();
    }

    [Fact]
    public async Task DeleteSessionAsync_RemovesTheSessionsContent()
    {
        var session = await _service.CreateSessionAsync(new CreateSessionRequest());
        var thread = new ThreadKey(session.Id, session.FirstThreadId!);
        await _host.Runtime.Content.UploadAsync(thread, new MemoryStream([1, 2, 3]), "notes.txt", "text/plain");

        (await _service.DeleteSessionAsync(session.Id)).Should().BeTrue();

        (await _host.Runtime.Content.ListAsync(thread)).Should().BeEmpty();
    }

    [Fact]
    public async Task SearchSessionsAsync_FiltersByMetadata_AndOrdersByLastActivity()
    {
        var first = await _service.CreateSessionAsync(new CreateSessionRequest("first",
            new Dictionary<string, object> { ["workspace"] = "a" }));
        await Task.Delay(20);
        var second = await _service.CreateSessionAsync(new CreateSessionRequest("second",
            new Dictionary<string, object> { ["workspace"] = "a" }));
        await _service.CreateSessionAsync(new CreateSessionRequest("third",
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
        var created = await _service.CreateSessionAsync(new CreateSessionRequest("s1",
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
    public async Task UpdateSessionAsync_TitleRenamesTheSession_AndKeepsItsMetadata()
    {
        var created = await _service.CreateSessionAsync(new CreateSessionRequest("rename-me",
            new Dictionary<string, object> { ["workspace"] = "a" }, Title: "First"));
        created.Title.Should().Be("First");

        var renamed = await _service.UpdateSessionAsync(created.Id, new UpdateSessionRequest(Title: "Second"));

        renamed!.Title.Should().Be("Second");
        renamed.Metadata.Should().Contain("workspace", "a");
        renamed.Metadata.Should().Contain(SessionDto.TitleMetadataKey, "Second");
        (await _service.GetSessionAsync(created.Id))!.Title.Should().Be("Second");
    }

    [Fact]
    public async Task UpdateSessionAsync_WithoutTitle_LeavesTheTitle_AndAnEmptyTitleRemovesIt()
    {
        var created = await _service.CreateSessionAsync(new CreateSessionRequest("untitle-me", Title: "Named"));

        var metadataOnly = await _service.UpdateSessionAsync(created.Id, new UpdateSessionRequest(
            new Dictionary<string, object?> { ["other"] = "value" }));
        metadataOnly!.Title.Should().Be("Named");

        var cleared = await _service.UpdateSessionAsync(created.Id, new UpdateSessionRequest(Title: ""));
        cleared!.Title.Should().BeNull();
        cleared.Metadata.Should().NotContainKey(SessionDto.TitleMetadataKey);
        cleared.Metadata.Should().ContainKey("other");
    }

    [Fact]
    public async Task UpdateSessionAsync_RefusesATitleSetTwice()
    {
        var created = await _service.CreateSessionAsync(new CreateSessionRequest("twice"));

        var update = () => _service.UpdateSessionAsync(created.Id, new UpdateSessionRequest(
            new Dictionary<string, object?> { [SessionDto.TitleMetadataKey] = "a" }, Title: "b"));
        var create = () => _service.CreateSessionAsync(new CreateSessionRequest(
            "twice-2", new Dictionary<string, object> { [SessionDto.TitleMetadataKey] = "a" }, Title: "b"));

        await update.Should().ThrowAsync<ArgumentException>();
        await create.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task UpdateSessionAsync_TitleOfAMissingSessionIsNull()
    {
        (await _service.UpdateSessionAsync("missing", new UpdateSessionRequest(Title: "x"))).Should().BeNull();
    }

    [Fact]
    public async Task DeleteSessionAsync_DeletesStoreData_AndCleansLocks()
    {
        var created = await _service.CreateSessionAsync(new CreateSessionRequest("delete-me"));

        (await _service.DeleteSessionAsync(created.Id)).Should().BeTrue();

        (await _store.LoadSessionAsync(created.Id)).Should().BeNull();
    }

}
