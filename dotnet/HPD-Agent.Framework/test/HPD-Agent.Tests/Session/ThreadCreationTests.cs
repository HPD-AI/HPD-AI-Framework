using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;

namespace HPD.Agent.Tests.Session;

public sealed class ThreadCreationTests
{
    [Fact]
    public async Task CreateThreadWritesNameDescriptionTagsAndMetadataTogether()
    {
        await using var agent = await BuildAsync();
        var created = await agent.CreateSessionAsync();
        var session = created.SessionId;

        var id = (await agent.CreateThreadAsync(
            session,
            "side",
            "Side",
            "A side conversation",
            ["draft"],
            new Dictionary<string, object?> { ["topic"] = "q3", ["ignored"] = null })).ThreadId;

        var descriptor = await agent.SessionStore.GetThreadAsync(new ThreadKey(session, id));
        Assert.NotNull(descriptor);
        Assert.Equal("Side", descriptor.Name);
        Assert.Equal("A side conversation", descriptor.Description);
        Assert.Equal(["draft"], descriptor.Tags);
        Assert.Equal("q3", descriptor.Metadata["topic"].ToString());
        Assert.False(descriptor.Metadata.ContainsKey("ignored"));
        Assert.DoesNotContain(await ReadEventsAsync(agent, new ThreadKey(session, id)), evt => evt is ThreadUpdatedEvent);
    }

    [Fact]
    public async Task CreateThreadRefusesATakenIdAndAMissingSession()
    {
        await using var agent = await BuildAsync();
        var created = await agent.CreateSessionAsync();
        var session = created.SessionId;

        var taken = await Assert.ThrowsAsync<ThreadExistsException>(
            () => agent.CreateThreadAsync(session, created.ThreadId));
        Assert.Equal(new ThreadKey(session, created.ThreadId), taken.Thread);
        await Assert.ThrowsAsync<SessionNotFoundException>(
            () => agent.CreateThreadAsync("missing", "t"));
    }

    [Fact]
    public async Task CreateSessionRecordsItsFirstThread()
    {
        await using var agent = await BuildAsync();
        var created = await agent.CreateSessionAsync();
        var session = created.SessionId;

        Assert.NotEqual("main", created.ThreadId);
        var stored = await agent.SessionStore.LoadSessionAsync(session);
        Assert.Equal(created.ThreadId, stored!.FirstThreadId);
        var threads = await agent.SessionStore.CollectThreadDescriptorsAsync(session);
        Assert.Equal(created.ThreadId, Assert.Single(threads).Key.ThreadId);
        Assert.NotNull(await agent.SessionStore.GetThreadAsync(created.Key));
    }

    [Fact]
    public async Task ForkWritesNameDescriptionAndTagsWithTheTarget()
    {
        await using var agent = await BuildAsync();
        var created = await agent.CreateSessionAsync();
        var session = created.SessionId;

        var result = await agent.ForkThreadAsync(
            session,
            created.ThreadId,
            "alt",
            fromMessageId: null,
            new ThreadForkOptions { Name = "Alternative", Description = "Try another plan", Tags = ["idea"] });

        var descriptor = await agent.SessionStore.GetThreadAsync(result.Target);
        Assert.NotNull(descriptor);
        Assert.Equal("Alternative", descriptor.Name);
        Assert.Equal("Try another plan", descriptor.Description);
        Assert.Equal(["idea"], descriptor.Tags);
        var events = await ReadEventsAsync(agent, result.Target);
        Assert.IsType<ThreadCreatedEvent>(events[0]);
        Assert.DoesNotContain(events, evt => evt is ThreadUpdatedEvent);
    }

    [Fact]
    public async Task RetriedForkWithADifferentNameIsAConflict()
    {
        await using var agent = await BuildAsync();
        var created = await agent.CreateSessionAsync();
        var session = created.SessionId;
        var options = new ThreadForkOptions { Name = "First", ForkId = "op-1" };

        var first = await agent.ForkThreadAsync(session, created.ThreadId, "alt", null, options);
        var retried = await agent.ForkThreadAsync(session, created.ThreadId, "alt", null, options);
        Assert.Equal(first.ForkId, retried.ForkId);

        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(
            () => agent.ForkThreadAsync(session, created.ThreadId, "alt", null, options with { Name = "Second" }));
        Assert.Equal("thread_fork_operation_payload_conflict", conflict.Message);
    }

    [Fact]
    public async Task ForkCopiesAnUnrecognizedEvent()
    {
        await using var agent = await BuildAsync();
        var created = await agent.CreateSessionAsync();
        var session = created.SessionId;
        var unknown = TestEventApplication.Codec.DeserializeEvent(
            """{"version":"1.0","type":"MISSING_EVENT","note":"kept"}""");
        foreach (var evt in new AgentEvent[]
        {
            new TextMessageStartEvent("m1", "assistant"),
            new TextDeltaEvent("hello", "m1"),
            unknown,
            new TextMessageEndEvent("m1")
        })
            await agent.SessionStore.AppendThreadEventAsync(session, created.ThreadId, evt);

        var result = await agent.ForkThreadAsync(session, created.ThreadId, "alt", "m1");

        var copy = Assert.Single((await ReadEventsAsync(agent, result.Target)).OfType<UnrecognizedAgentEvent>());
        Assert.Equal("MISSING_EVENT", copy.Discriminator);
        Assert.Equal("alt", copy.ThreadId);
        Assert.Equal("kept", copy.Payload!["note"].GetString());
    }

    private static async Task<List<AgentEvent>> ReadEventsAsync(AgentRuntime agent, ThreadKey thread)
    {
        var events = new List<AgentEvent>();
        await foreach (var batch in agent.SessionStore.ReadThreadEventsAsync(
                           thread, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            events.AddRange(batch.Events);
        return events;
    }

    private static Task<AgentRuntime> BuildAsync() =>
        new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("thread-creation-test", new AgentConfig { Name = "thread-creation-test" }
                .WithChatClient(new FakeChatClient()))
            .BuildAsync();
}
