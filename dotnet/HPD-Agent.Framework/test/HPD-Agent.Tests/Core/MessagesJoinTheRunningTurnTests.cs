using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

public sealed class MessagesJoinTheRunningTurnTests
{
    private const string Thread = "main";

    [Fact]
    public async Task MessageSentWhileTheTurnRuns_JoinsThatTurn()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);
        var sessionId = await agent.CreateSessionAsync();

        var first = agent.RunAsync(Message(sessionId, "first"));
        var started = Assert.IsType<AgentAdmission.Started>(await first.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        await client.WaitForCallAsync(1);

        var run = agent.RunAsync(Message(sessionId, "joined"));

        var joined = Assert.IsType<AgentAdmission.Joined>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(started.ThreadExecutionId, joined.ThreadExecutionId);
        var notRun = Assert.IsType<AgentInputResult.NotRun>(await run.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Same(joined, notRun.Admission);

        client.ReleaseAll();
        await first.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, client.Calls.Count);
        Assert.Contains(client.Calls[1], message => message.Role == ChatRole.User && message.Text == "joined");
    }

    [Fact]
    public async Task MessageSentToAnIdleThread_StartsATurn()
    {
        var client = new GatedChatClient();
        client.ReleaseAll();
        await using var agent = await BuildAsync(client);
        var sessionId = await agent.CreateSessionAsync();

        var run = agent.RunAsync(Message(sessionId, "hello"));

        Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task UnreadMessages_AreAnsweredAfterTheTurnIsCancelled()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);
        var sessionId = await agent.CreateSessionAsync();

        var first = agent.RunAsync(Message(sessionId, "first"));
        var started = Assert.IsType<AgentAdmission.Started>(await first.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        await client.WaitForCallAsync(1);
        Assert.IsType<AgentAdmission.Joined>(
            await agent.RunAsync(Message(sessionId, "one")).Started.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsType<AgentAdmission.Joined>(
            await agent.RunAsync(Message(sessionId, "two")).Started.WaitAsync(TimeSpan.FromSeconds(10)));

        // The turn is still inside its first model call, so neither message has been read.
        var cancel = await ThreadExecutionControllerRegistry.For(agent.SessionStore)
            .CancelAsync(new ThreadKey(sessionId, Thread), started.ThreadExecutionId, "test");
        Assert.True(cancel.Accepted);
        await Task.WhenAny(first.Completion).WaitAsync(TimeSpan.FromSeconds(10));
        client.ReleaseAll();

        // The follow-up turn answers both unread messages in one model call.
        await client.WaitForCallAsync(2);
        var followUp = client.Calls[^1];
        Assert.Contains(followUp, message => message.Role == ChatRole.User && message.Text == "one");
        Assert.Contains(followUp, message => message.Role == ChatRole.User && message.Text == "two");
    }

    private static UserMessagesInputEvent Message(string sessionId, string text) => new()
    {
        SessionId = sessionId,
        ThreadId = Thread,
        Messages = [new ChatMessage(ChatRole.User, text)]
    };

    private static Task<AgentRuntime> BuildAsync(IChatClient client) =>
        new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("join", new AgentConfig
            {
                Name = "join",
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            })
            .BuildAsync();

    /// <summary>Records each model call and holds it until released or cancelled.</summary>
    private sealed class GatedChatClient : IChatClient
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<IReadOnlyList<ChatMessage>> _calls = new();

        public IReadOnlyList<IReadOnlyList<ChatMessage>> Calls => _calls.ToArray();

        public void ReleaseAll() => _release.TrySetResult();

        public async Task WaitForCallAsync(int count)
        {
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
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
