using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>Which inputs a turn answers, who sent them, and that both are stored.</summary>
public sealed class TurnInputsTests
{
    private const string Thread = "main";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Started_CarriesTheInputsClientInputIdAndAuthor()
    {
        var client = new GatedChatClient();
        client.ReleaseAll();
        await using var agent = await BuildAsync(client);
        var sessionId = await agent.CreateSessionAsync();

        var run = agent.RunAsync(Message(sessionId, "hello", "input-1", "user-1", "Ada"));
        var started = Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(Timeout));
        await run.Completion.WaitAsync(Timeout);

        var startedEvent = await StartedEventAsync(agent.SessionStore, sessionId, started.ThreadExecutionId);
        Assert.Equal(new[] { new AgentTurnInput("input-1", "user-1", "Ada") }, startedEvent.Inputs);
    }

    [Fact]
    public async Task Started_ListsAnInputWithoutClientInputIdOrAuthor()
    {
        var client = new GatedChatClient();
        client.ReleaseAll();
        await using var agent = await BuildAsync(client);
        var sessionId = await agent.CreateSessionAsync();

        var run = agent.RunAsync(Message(sessionId, "hello"));
        var started = Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(Timeout));
        await run.Completion.WaitAsync(Timeout);

        Assert.Equal(
            [new AgentTurnInput(null)],
            (await StartedEventAsync(agent.SessionStore, sessionId, started.ThreadExecutionId)).Inputs);
    }

    [Fact]
    public async Task FollowUpTurnOfJoinedMessages_ReportsEveryInput()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);
        var sessionId = await agent.CreateSessionAsync();

        var followUp = await RunFollowUpTurnAsync(agent, client, sessionId);

        Assert.Equal(
            new[] { new AgentTurnInput("input-1", "user-1", "Ada"), new AgentTurnInput("input-2", "user-2", "Grace") },
            followUp.Inputs);
    }

    [Fact]
    public async Task FollowUpInputsAndMessageAuthors_SurviveARestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-agent-turn-inputs-{Guid.NewGuid():N}");
        try
        {
            var client = new GatedChatClient();
            string sessionId;
            string followUpExecutionId;
            await using (var agent = await BuildAsync(client, new FileSessionStore(directory, TestEventApplication.Codec)))
            {
                sessionId = await agent.CreateSessionAsync();
                followUpExecutionId = (await RunFollowUpTurnAsync(agent, client, sessionId)).ThreadExecutionId!;
            }

            await using var restarted = await BuildAsync(client, new FileSessionStore(directory, TestEventApplication.Codec));
            var started = await StartedEventAsync(restarted.SessionStore, sessionId, followUpExecutionId);
            Assert.Equal(
                new[] { new AgentTurnInput("input-1", "user-1", "Ada"), new AgentTurnInput("input-2", "user-2", "Grace") },
                started.Inputs);

            var thread = await restarted.SessionStore.ProjectThreadAsync(
                sessionId, Thread, ThreadProjectionPurpose.ThreadHistory);
            Assert.NotNull(thread);
            var one = Assert.Single(thread.Messages, message => message.Text == "one");
            Assert.Equal("Ada", one.AuthorName);
            Assert.Equal("user-1", one.GetAuthorId());
            var two = Assert.Single(thread.Messages, message => message.Text == "two");
            Assert.Equal("Grace", two.AuthorName);
            Assert.Equal("user-2", two.GetAuthorId());
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task AuthorId_RoundTripsOnTheStoredUserMessage()
    {
        var client = new GatedChatClient();
        client.ReleaseAll();
        await using var agent = await BuildAsync(client);
        var sessionId = await agent.CreateSessionAsync();

        await agent.RunAsync(Message(sessionId, "hello", "input-1", "user-1", "Ada")).Completion.WaitAsync(Timeout);

        var events = await agent.SessionStore.CollectThreadEventsAsync(sessionId, Thread);
        var stored = Assert.Single(events!.OfType<UserMessageEvent>());
        Assert.Equal("Ada", stored.AuthorName);
        Assert.Equal("user-1", stored.AuthorId);

        var thread = await agent.SessionStore.ProjectThreadAsync(sessionId, Thread, ThreadProjectionPurpose.ThreadHistory);
        var message = Assert.Single(thread!.Messages, message => message.Role == ChatRole.User);
        Assert.Equal("Ada", message.AuthorName);
        Assert.Equal("user-1", message.GetAuthorId());
    }

    [Fact]
    public void AuthorId_IsReadFromASerializedMessage()
    {
        // A hosted client sets it as message data: additionalProperties["hpd.message.authorId"].
        var message = JsonSerializer.Deserialize<ChatMessage>(
            """{"role":"user","authorName":"Ada","additionalProperties":{"hpd.message.authorId":"user-1"},"contents":[{"$type":"text","text":"hi"}]}""",
            AIJsonUtilities.DefaultOptions);

        Assert.Equal("user-1", message!.GetAuthorId());
        Assert.Null(message.WithAuthorId(null).GetAuthorId());
    }

    // Two messages join a turn that is cancelled before it reads them; a follow-up turn answers both.
    private static async Task<ThreadExecutionStartedEvent> RunFollowUpTurnAsync(
        AgentRuntime agent,
        GatedChatClient client,
        string sessionId)
    {
        var first = agent.RunAsync(Message(sessionId, "first", "input-0"));
        var started = Assert.IsType<AgentAdmission.Started>(await first.Started.WaitAsync(Timeout));
        await client.WaitForCallAsync(1);
        Assert.IsType<AgentAdmission.Joined>(
            await agent.RunAsync(Message(sessionId, "one", "input-1", "user-1", "Ada")).Started.WaitAsync(Timeout));
        Assert.IsType<AgentAdmission.Joined>(
            await agent.RunAsync(Message(sessionId, "two", "input-2", "user-2", "Grace")).Started.WaitAsync(Timeout));

        var cancel = await ThreadExecutionControllerRegistry.For(agent.SessionStore)
            .CancelAsync(new ThreadKey(sessionId, Thread), started.ThreadExecutionId, "test");
        Assert.True(cancel.Accepted);
        await Task.WhenAny(first.Completion).WaitAsync(Timeout);
        client.ReleaseAll();

        // Waits until the follow-up turn has finished, so its journal is complete.
        var deadline = DateTimeOffset.UtcNow + Timeout;
        while (true)
        {
            var events = await agent.SessionStore.CollectThreadEventsAsync(sessionId, Thread) ?? [];
            var followUp = events.OfType<ThreadExecutionStartedEvent>()
                .FirstOrDefault(evt => evt.ThreadExecutionId != started.ThreadExecutionId);
            if (followUp is not null && events.OfType<ThreadExecutionFinishedEvent>()
                    .Any(evt => evt.ThreadExecutionId == followUp.ThreadExecutionId))
                return followUp;
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("The follow-up turn did not finish.");
            await Task.Delay(10);
        }
    }

    private static async Task<ThreadExecutionStartedEvent> StartedEventAsync(
        ISessionStore store,
        string sessionId,
        string threadExecutionId)
    {
        var events = await store.CollectThreadEventsAsync(sessionId, Thread);
        return Assert.Single(events!.OfType<ThreadExecutionStartedEvent>(),
            evt => evt.ThreadExecutionId == threadExecutionId);
    }

    private static UserMessagesInputEvent Message(
        string sessionId,
        string text,
        string? clientInputId = null,
        string? authorId = null,
        string? authorName = null) => new()
    {
        SessionId = sessionId,
        ThreadId = Thread,
        ClientInputId = clientInputId,
        Messages = [new ChatMessage(ChatRole.User, text) { AuthorName = authorName }.WithAuthorId(authorId)]
    };

    private static Task<AgentRuntime> BuildAsync(IChatClient client, ISessionStore? store = null) =>
        (store is null
                ? new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
                : new AgentRuntimeBuilder(TestChatProviderComposition.Create(client)).WithSessionStore(store))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("turn-inputs", new AgentConfig
            {
                Name = "turn-inputs",
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            })
            .BuildAsync();

    /// <summary>Records each model call and holds it until released or cancelled.</summary>
    private sealed class GatedChatClient : IChatClient
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<IReadOnlyList<ChatMessage>> _calls = new();

        public void ReleaseAll() => _release.TrySetResult();

        public async Task WaitForCallAsync(int count)
        {
            var deadline = DateTimeOffset.UtcNow + Timeout;
            while (_calls.Count < count)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                    throw new TimeoutException($"Expected {count} model calls; saw {_calls.Count}.");
                await Task.Delay(10);
            }
        }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            _calls.Enqueue(messages.ToList());
            await _release.Task.WaitAsync(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _calls.Enqueue(messages.ToList());
            await _release.Task.WaitAsync(cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("gated", null, "test-model") : null;

        public void Dispose() { }
    }
}
