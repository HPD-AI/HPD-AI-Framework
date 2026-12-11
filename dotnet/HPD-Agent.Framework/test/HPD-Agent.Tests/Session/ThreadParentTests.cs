using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Session;

/// <summary>A thread created with a parent is stored beneath it, and its events are routed beneath it live and on replay.</summary>
public sealed class ThreadParentTests
{
    private static Task<AgentRuntime> BuildAsync(FakeChatClient client, ISessionStore store) =>
        new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithSessionStore(store)
            .AddAgent("agent", new AgentConfig
            {
                Name = "Agent",
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            })
            .BuildAsync();

    private static async Task<List<AgentEventDelivery>> RunAndObserveAsync(
        AgentRuntime runtime, FakeChatClient client, ThreadKey anchor, ThreadKey thread)
    {
        var observation = runtime.Observe(ThreadSetScope.Thread(anchor));
        client.EnqueueTextResponse("hello");
        await runtime.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "hi")],
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId
        });
        await observation.DisposeAsync();
        var seen = new List<AgentEventDelivery>();
        await foreach (var item in observation.ReadAsync(ThreadSetReadStart.Live))
            seen.Add(item.Delivery);
        return seen;
    }

    private static async Task<List<AgentEventDelivery>> ReplayAsync(ISessionStore store, ThreadKey thread)
    {
        var replayed = new List<AgentEventDelivery>();
        await foreach (var batch in store.ReadThreadDeliveriesAsync(
                           thread, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            replayed.AddRange(batch.Deliveries);
        return replayed;
    }

    [Fact]
    public async Task AThreadCreatedWithAParent_KeepsItAfterARestart_AndRoutesBeneathItLive()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-thread-parent-{Guid.NewGuid():N}");
        try
        {
            var client = new FakeChatClient();
            string sessionId;
            ThreadKey main, child;
            await using (var runtime = await BuildAsync(client, new FileSessionStore(directory, TestEventApplication.Codec)))
            {
                main = (await runtime.CreateSessionAsync()).Key;
                sessionId = main.SessionId;
                child = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "child", parent: main)).ThreadId);

                var live = await RunAndObserveAsync(runtime, client, main, child);

                var fromChild = live.Where(delivery => delivery.Route.Origin == child).ToList();
                Assert.NotEmpty(fromChild);
                Assert.All(fromChild, delivery => Assert.Equal([main, child], delivery.Route.Path));
            }

            var reopened = new FileSessionStore(directory, TestEventApplication.Codec);
            Assert.Equal(main, (await reopened.GetThreadAsync(child))!.Parent);
            var replayed = await ReplayAsync(reopened, child);
            Assert.NotEmpty(replayed);
            Assert.All(replayed, delivery => Assert.Equal([main, child], delivery.Route.Path));

            // A new process learns the stored parent when it next runs the thread.
            await using (var restarted = await BuildAsync(client, reopened))
            {
                var live = await RunAndObserveAsync(restarted, client, main, child);

                var fromChild = live.Where(delivery => delivery.Route.Origin == child).ToList();
                Assert.NotEmpty(fromChild);
                Assert.All(fromChild, delivery => Assert.Equal([main, child], delivery.Route.Path));
            }
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task AParentMustExist_AndCannotBeTheThreadItself()
    {
        await using var runtime = await BuildAsync(new FakeChatClient(), new InMemorySessionStore(TestEventApplication.Codec));
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;

        await Assert.ThrowsAsync<SessionNotFoundException>(() =>
            runtime.CreateThreadAsync(sessionId, "child", parent: new ThreadKey(sessionId, "missing")));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            runtime.CreateThreadAsync(sessionId, "child", parent: new ThreadKey(sessionId, "child")));
        Assert.Null(await runtime.SessionStore.GetThreadAsync(new ThreadKey(sessionId, "child")));
    }

    [Fact]
    public async Task AParentCanBeInAnotherSession()
    {
        var client = new FakeChatClient();
        await using var runtime = await BuildAsync(client, new InMemorySessionStore(TestEventApplication.Codec));
        var caller = (await runtime.CreateSessionAsync()).Key;
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;
        var child = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "child", parent: caller)).ThreadId);

        var live = await RunAndObserveAsync(runtime, client, caller, child);

        Assert.Contains(live, delivery => delivery.Route.Origin == child);
        Assert.All(live, delivery => Assert.Equal([caller, child], delivery.Route.Path));
        Assert.All(await ReplayAsync(runtime.SessionStore, child),
            delivery => Assert.Equal([caller, child], delivery.Route.Path));
    }

    [Fact]
    public async Task ADeletedThread_CanBeCreatedAgainBeneathAnotherParent()
    {
        var client = new FakeChatClient();
        await using var runtime = await BuildAsync(client, new InMemorySessionStore(TestEventApplication.Codec));
        var main = (await runtime.CreateSessionAsync()).Key;
        var sessionId = main.SessionId;
        var other = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "other")).ThreadId);
        var child = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "child", parent: main)).ThreadId);
        await RunAndObserveAsync(runtime, client, main, child);

        await runtime.DeleteThreadAsync(sessionId, child.ThreadId);
        await runtime.CreateThreadAsync(sessionId, child.ThreadId, parent: other);
        var live = await RunAndObserveAsync(runtime, client, other, child);

        Assert.Contains(live, delivery => delivery.Route.Origin == child);
        Assert.All(live, delivery => Assert.Equal([other, child], delivery.Route.Path));
    }
}
