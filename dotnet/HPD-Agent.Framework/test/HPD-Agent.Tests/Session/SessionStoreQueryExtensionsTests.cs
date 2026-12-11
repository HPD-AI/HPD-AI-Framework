using HPD.Agent.Tests.Infrastructure;

namespace HPD.Agent.Tests.Session;

public sealed class SessionStoreQueryExtensionsTests
{
    [Fact]
    public async Task SearchFiltersByMetadataAndPagesByRecentActivity()
    {
        await using var agent = await BuildAsync();
        var store = agent.SessionStore;
        var a = (await agent.CreateSessionAsync(metadata: new() { ["user"] = "u-1" })).SessionId;
        var b = (await agent.CreateSessionAsync(metadata: new() { ["user"] = "u-1" })).SessionId;
        await agent.CreateSessionAsync(metadata: new() { ["user"] = "u-2" });
        await store.UpdateSessionAsync(a, new Dictionary<string, object?> { ["touched"] = "yes" });

        var matches = await store.SearchSessionsAsync(new SessionSearch { Metadata = { ["user"] = "u-1" } });
        Assert.Equal([a, b], matches.Select(session => session.Id));

        var page = await store.SearchSessionsAsync(new SessionSearch { Metadata = { ["user"] = "u-1" }, Skip = 1, Take = 1 });
        Assert.Equal([b], page.Select(session => session.Id));
    }

    [Fact]
    public async Task UpdateSessionMergesMetadataAndNullRemovesAKey()
    {
        await using var agent = await BuildAsync();
        var id = (await agent.CreateSessionAsync(metadata: new() { ["keep"] = "1", ["drop"] = "2" })).SessionId;

        var updated = await agent.SessionStore.UpdateSessionAsync(
            id,
            new Dictionary<string, object?> { ["drop"] = null, ["title"] = "Q3" });

        Assert.NotNull(updated);
        var reloaded = await agent.SessionStore.LoadSessionAsync(id);
        Assert.Equal("1", reloaded!.Metadata["keep"].ToString());
        Assert.Equal("Q3", reloaded.Metadata["title"].ToString());
        Assert.False(reloaded.Metadata.ContainsKey("drop"));
        Assert.Null(await agent.SessionStore.UpdateSessionAsync("missing", new Dictionary<string, object?>()));
    }

    [Fact]
    public async Task UpdateThreadChangesOnlyTheGivenFields()
    {
        await using var agent = await BuildAsync();
        var session = (await agent.CreateSessionAsync()).SessionId;
        var thread = (await agent.CreateThreadAsync(session, threadId: "t", name: "first")).ThreadId;

        var updated = await agent.SessionStore.UpdateThreadAsync(session, thread, tags: ["keep"]);

        Assert.NotNull(updated);
        var projected = await agent.SessionStore.ProjectThreadAsync(session, thread, ThreadProjectionPurpose.ThreadHistory);
        Assert.Equal("first", projected!.Name);
        Assert.Equal(["keep"], projected.Tags!);
        Assert.Null(await agent.SessionStore.UpdateThreadAsync(session, "missing", name: "x"));
    }

    private static Task<AgentRuntime> BuildAsync() =>
        new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("store-query-test", new AgentConfig { Name = "store-query-test" }
                .WithChatClient(new FakeChatClient()))
            .BuildAsync();
}
