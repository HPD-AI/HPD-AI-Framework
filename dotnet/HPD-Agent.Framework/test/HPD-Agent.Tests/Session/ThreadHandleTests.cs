using HPD.Agent.Channels;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Session;

/// <summary>Thread handles and the session's first thread (proposal 055).</summary>
public sealed class ThreadHandleTests
{
    [Fact]
    public async Task CreateSessionReturnsItsGeneratedFirstThread()
    {
        await using var runtime = await BuildAsync(out _);

        var chat = await runtime.CreateSessionAsync("s1");

        Assert.Equal("s1", chat.SessionId);
        Assert.NotEqual("main", chat.ThreadId);
        var session = await runtime.SessionStore.LoadSessionAsync("s1");
        Assert.Equal(chat.ThreadId, session!.FirstThreadId);
        var threads = await runtime.SessionStore.CollectThreadDescriptorsAsync("s1");
        Assert.Equal([chat.ThreadId], threads.Select(static descriptor => descriptor.Key.ThreadId));
    }

    [Fact]
    public async Task HandleRunsContinueOneThreadAndReportIt()
    {
        await using var runtime = await BuildAsync(out var client);
        client.EnqueueTextResponse("Hi Atlas.");
        client.EnqueueTextResponse("You are Atlas.");

        var chat = await runtime.CreateSessionAsync();
        var first = await chat.RunAsync("Hi, I'm Atlas.");
        var second = await chat.RunAsync("What's my name?");

        Assert.Equal(chat.Key, first.Thread);
        Assert.Equal(chat.Key, second.Thread);
        Assert.Equal("You are Atlas.", second.Text);
        var thread = await chat.ProjectAsync();
        Assert.Equal(4, thread!.Messages.Count);
    }

    [Fact]
    public async Task ARunNamingOnlyTheSessionGoesToTheFirstThreadAfterAFork()
    {
        await using var runtime = await BuildAsync(out var client);
        client.EnqueueTextResponse("one");
        client.EnqueueTextResponse("two");

        var chat = await runtime.CreateSessionAsync();
        await chat.RunAsync("first");
        var fork = await chat.ForkAsync("draft");
        var result = await runtime.RunAsync("second", chat.SessionId);

        Assert.Equal(new ThreadKey(chat.SessionId, "draft"), fork.Key);
        Assert.Equal(chat.Key, result.Thread);
    }

    [Fact]
    public async Task ARunWithoutASessionReportsTheSessionAndFirstThreadItCreated()
    {
        await using var runtime = await BuildAsync(out var client);
        client.EnqueueTextResponse("tagline");
        client.EnqueueTextResponse("shorter");

        var first = await runtime.RunAsync("Draft a tagline.");
        Assert.NotNull(first.Thread);
        var session = await runtime.SessionStore.LoadSessionAsync(first.Thread!.Value.SessionId);
        Assert.Equal(first.Thread.Value.ThreadId, session!.FirstThreadId);

        var next = await runtime.Thread(first.Thread.Value).RunAsync("Shorter.");
        Assert.Equal(first.Thread, next.Thread);
    }

    [Fact]
    public async Task OpenSessionReturnsTheFirstThread()
    {
        await using var runtime = await BuildAsync(out _);
        var chat = await runtime.CreateSessionAsync("s1");
        await chat.CreateChildAsync("side");

        var opened = await runtime.OpenSessionAsync("s1");

        Assert.Equal(chat, opened);
        await Assert.ThrowsAsync<SessionNotFoundException>(() => runtime.OpenSessionAsync("missing"));
    }

    [Fact]
    public async Task OnceTheFirstThreadIsDeletedTheCallerNamesTheThread()
    {
        await using var runtime = await BuildAsync(out var client);
        client.EnqueueTextResponse("on side");
        var chat = await runtime.CreateSessionAsync("s1");
        var side = await runtime.CreateThreadAsync("s1", "side");

        await chat.DeleteAsync();

        var run = await Assert.ThrowsAsync<AmbiguousThreadException>(() => runtime.RunAsync("hi", "s1"));
        Assert.Equal(["side"], run.AvailableThreads);
        await Assert.ThrowsAsync<AmbiguousThreadException>(() => runtime.OpenSessionAsync("s1"));
        var named = await side.RunAsync("hi");
        Assert.Equal(side.Key, named.Thread);
        Assert.Equal(chat.ThreadId, (await runtime.SessionStore.LoadSessionAsync("s1"))!.FirstThreadId);
    }

    [Fact]
    public async Task ASessionCreatedWithoutAThreadGetsItsFirstThreadOnFirstRun()
    {
        await using var runtime = await BuildAsync(out var client);
        client.EnqueueTextResponse("hello");
        await runtime.SessionStore.CreateSessionAsync("bare");

        var result = await runtime.RunAsync("hi", "bare");

        var session = await runtime.SessionStore.LoadSessionAsync("bare");
        Assert.NotNull(session!.FirstThreadId);
        Assert.Equal(new ThreadKey("bare", session.FirstThreadId!), result.Thread);
    }

    [Fact]
    public async Task ThreadOpensWithoutReadingAndFailsOnFirstUse()
    {
        await using var runtime = await BuildAsync(out _);

        var missing = runtime.Thread("missing", "t");

        Assert.Equal(new ThreadKey("missing", "t"), missing.Key);
        await Assert.ThrowsAsync<SessionNotFoundException>(() => missing.RunAsync("hi"));
    }

    [Fact]
    public async Task HandlesOnTheSameThreadAndRuntimeAreEqual()
    {
        await using var runtime = await BuildAsync(out _);
        await using var other = await BuildAsync(out _);

        Assert.Equal(runtime.Thread("s", "t"), runtime.Thread(new ThreadKey("s", "t")));
        Assert.Equal(runtime.Thread("s", "t").GetHashCode(), runtime.Thread("s", "t").GetHashCode());
        Assert.NotEqual(runtime.Thread("s", "t"), other.Thread("s", "t"));
        Assert.NotEqual(runtime.Thread("s", "t"), runtime.Thread("s", "u"));
        Assert.Equal(runtime.Thread("s", "u"), runtime.Thread("s", "t").Sibling("u"));
    }

    [Fact]
    public async Task AnInputNamingAnotherThreadIsRefused()
    {
        await using var runtime = await BuildAsync(out _);
        var chat = await runtime.CreateSessionAsync("s1");

        var refused = Assert.Throws<ArgumentException>(() => chat.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "hi")],
            SessionId = "s1",
            ThreadId = "elsewhere"
        }));
        Assert.Contains("ThreadHandleMismatch", refused.Message);
        var thread = await chat.ProjectAsync();
        Assert.Empty(thread!.Messages);
    }

    [Fact]
    public async Task CreateChildStoresItsParent()
    {
        await using var runtime = await BuildAsync(out _);
        var chat = await runtime.CreateSessionAsync("s1");

        var child = await chat.CreateChildAsync("child", "Child");

        var descriptor = await runtime.SessionStore.GetThreadAsync(child.Key);
        Assert.Equal(chat.Key, descriptor!.Parent);
        Assert.Equal("Child", descriptor.Name);
    }

    [Fact]
    public async Task SubscribeSeesThisThreadOnly()
    {
        await using var runtime = await BuildAsync(out var client);
        client.EnqueueTextResponse("mine");
        client.EnqueueTextResponse("theirs");
        var chat = await runtime.CreateSessionAsync();
        var sibling = await runtime.CreateThreadAsync(chat.SessionId, "sibling");
        var seen = new List<string>();
        using var subscription = chat.Subscribe<TextDeltaEvent>(evt => { lock (seen) seen.Add(evt.Text); });

        await chat.RunAsync("one");
        await sibling.RunAsync("two");
        await Task.Delay(100);

        lock (seen)
            Assert.Equal("mine", string.Concat(seen));
    }

    [Fact]
    public async Task FirstThreadIdRoundTripsThroughTheFileStore()
    {
        var path = Path.Combine(Path.GetTempPath(), "hpd-055-" + Guid.NewGuid().ToString("N"));
        try
        {
            string firstThreadId;
            var store = new FileSessionStore(path, TestEventApplication.Codec);
            await using (var runtime = await BuildAsync(out _, store))
                firstThreadId = (await runtime.CreateSessionAsync("s1")).ThreadId;

            var reopened = new FileSessionStore(path, TestEventApplication.Codec);
            await using var again = await BuildAsync(out _, reopened);
            Assert.Equal(firstThreadId, (await again.OpenSessionAsync("s1")).ThreadId);
        }
        finally
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task ASessionAgentBindingWithoutAThreadAnswersOnTheFirstThread()
    {
        await using var runtime = await BuildAsync(out _);
        var chat = await runtime.CreateSessionAsync("s1");
        var channel = await runtime.Channels.GetOrOpenAsync(
            new ChannelKey("test", "first-thread"),
            new ChannelOptions { Session = _ => ValueTask.FromResult<string?>("s1") });

        var resolution = await channel.ResolveAsync(null);

        Assert.Equal(chat.Key, resolution.Thread);
    }

    private static Task<AgentRuntime> BuildAsync(out FakeChatClient client, ISessionStore? store = null)
    {
        client = new FakeChatClient();
        var builder = new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("thread-handle-test", new AgentConfig { Name = "thread-handle-test" }.WithChatClient(client));
        if (store is not null)
            builder = builder.WithSessionStore(store);
        return builder.BuildAsync();
    }
}
