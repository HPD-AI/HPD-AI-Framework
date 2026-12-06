using System.Runtime.CompilerServices;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>ReplaceMessageAsync replaces a committed message of a thread as a queued execution of its own.</summary>
public sealed class ReplaceMessageTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Replace_CommitsTheEvent_AndHistoryAndTheNextTurnSeeTheReplacement()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("The full answer, which was cut off.");
        client.EnqueueTextResponse("Go on.");
        await using var runtime = await BuildAsync(client);
        var session = await runtime.CreateSessionAsync();
        var thread = new ThreadKey(session, "main");
        await runtime.RunAsync("Tell me.", sessionId: session).WaitAsync(Timeout);
        var answer = (await MessagesAsync(runtime, thread)).Single(message => message.Role == ChatRole.Assistant);

        await runtime.ReplaceMessageAsync(
                thread, answer.MessageId!, new ChatMessage(ChatRole.Assistant, "The full"), "heard")
            .AsTask().WaitAsync(Timeout);

        var events = await runtime.SessionStore.CollectThreadEventsAsync(thread);
        var replaced = Assert.Single(events!.OfType<ThreadMessageReplacedEvent>());
        Assert.Equal(answer.MessageId, replaced.MessageId);
        Assert.Equal(answer.MessageId, replaced.Replacement.MessageId);
        Assert.Equal("heard", replaced.Reason);
        var started = events!.OfType<ThreadExecutionStartedEvent>().Last();
        Assert.Equal(started.ThreadExecutionId, replaced.ThreadExecutionId);

        var history = await MessagesAsync(runtime, thread);
        Assert.Equal(["user:Tell me.", "assistant:The full"], history.Select(Describe));
        Assert.Equal(answer.MessageId, history[1].MessageId);
        Assert.Equal(answer.CreatedAt, history[1].CreatedAt);

        await runtime.RunAsync("And?", sessionId: session).WaitAsync(Timeout);
        var request = client.CapturedRequests[^1];
        Assert.Equal("The full", request.Single(message => message.Role == ChatRole.Assistant).Text);
        Assert.DoesNotContain(request, message => message.Text.Contains("cut off", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replace_IsKeptAcrossARestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-agent-replace-{Guid.NewGuid():N}");
        try
        {
            var client = new FakeChatClient();
            client.EnqueueTextResponse("Original reply.");
            ThreadKey thread;
            await using (var runtime = await BuildAsync(client, new FileSessionStore(directory, TestEventApplication.Codec)))
            {
                var session = await runtime.CreateSessionAsync();
                thread = new ThreadKey(session, "main");
                await runtime.RunAsync("Hi.", sessionId: session).WaitAsync(Timeout);
                var answer = (await MessagesAsync(runtime, thread)).Single(message => message.Role == ChatRole.Assistant);
                await runtime.ReplaceMessageAsync(
                        thread, answer.MessageId!, new ChatMessage(ChatRole.Assistant, "Orig"), "heard")
                    .AsTask().WaitAsync(Timeout);
            }

            await using var restarted = await BuildAsync(client, new FileSessionStore(directory, TestEventApplication.Codec));
            Assert.Equal(["user:Hi.", "assistant:Orig"], (await MessagesAsync(restarted, thread)).Select(Describe));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Replace_ReachesObserversWithTheLabelsOfItsOptions()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("Long reply.");
        await using var runtime = await BuildAsync(client);
        var session = await runtime.CreateSessionAsync();
        var thread = new ThreadKey(session, "main");
        await runtime.RunAsync("Hi.", sessionId: session).WaitAsync(Timeout);
        var answer = (await MessagesAsync(runtime, thread)).Single(message => message.Role == ChatRole.Assistant);
        var labels = new Dictionary<string, string> { ["channel.kind"] = "voice", ["channel.key"] = "call-1" };

        await using var observation = runtime.Observe(ThreadSetScope.Session(session));
        await runtime.ReplaceMessageAsync(
                thread,
                answer.MessageId!,
                new ChatMessage(ChatRole.Assistant, "Long"),
                "heard",
                new AgentRunOptions { Labels = labels })
            .AsTask().WaitAsync(Timeout);
        await observation.DisposeAsync();
        var seen = new List<AgentEvent>();
        await foreach (var item in observation.ReadAsync(ThreadSetReadStart.Live))
            seen.Add(item.Delivery.Event);

        var replaced = Assert.Single(seen.OfType<ThreadMessageReplacedEvent>());
        Assert.Equal(answer.MessageId, replaced.MessageId);
        Assert.Equal("Long", replaced.Replacement.Text);
        var started = Assert.Single(seen.OfType<ThreadExecutionStartedEvent>());
        Assert.All(
            seen.Where(evt => evt.ThreadExecutionId == started.ThreadExecutionId),
            evt => Assert.Equal("call-1", evt.Labels?["channel.key"]));
        Assert.Contains(seen, evt => evt is ThreadExecutionFinishedEvent);
    }

    [Fact]
    public async Task Replace_OfAMessageTheThreadDoesNotHold_IsRefusedAndWritesNoReplacement()
    {
        await using var runtime = await BuildAsync(new FakeChatClient());
        var session = await runtime.CreateSessionAsync();
        var thread = new ThreadKey(session, "main");
        await runtime.SayAsync(thread, "Hello.").AsTask().WaitAsync(Timeout);

        var refused = await Assert.ThrowsAsync<ThreadMessageNotFoundException>(
            () => runtime.ReplaceMessageAsync(
                    thread, "no-such-message", new ChatMessage(ChatRole.Assistant, "x"), "heard")
                .AsTask().WaitAsync(Timeout));

        Assert.Equal("no-such-message", refused.MessageId);
        Assert.Equal(thread, refused.Thread);
        var events = await runtime.SessionStore.CollectThreadEventsAsync(thread);
        Assert.Empty(events!.OfType<ThreadMessageReplacedEvent>());
        Assert.Equal(["assistant:Hello."], (await MessagesAsync(runtime, thread)).Select(Describe));
    }

    [Fact]
    public async Task Replace_WithAnotherMessageIdOnTheReplacement_IsRefused()
    {
        await using var runtime = await BuildAsync(new FakeChatClient());
        var session = await runtime.CreateSessionAsync();

        await Assert.ThrowsAsync<ArgumentException>(
            () => runtime.ReplaceMessageAsync(
                    new ThreadKey(session, "main"),
                    "message-1",
                    new ChatMessage(ChatRole.Assistant, "x") { MessageId = "message-2" },
                    "heard")
                .AsTask());
    }

    [Fact]
    public async Task Replace_OnABusyThread_WaitsBehindTheRunningTurn()
    {
        var client = new GatedChatClient();
        await using var runtime = await BuildAsync(client);
        var session = await runtime.CreateSessionAsync();
        var thread = new ThreadKey(session, "main");
        await runtime.SayAsync(thread, "Earlier words.").AsTask().WaitAsync(Timeout);
        var said = Assert.Single(await MessagesAsync(runtime, thread));
        var turn = runtime.RunAsync("hold", sessionId: session);
        await client.Entered.Task.WaitAsync(Timeout);

        var replace = runtime.ReplaceMessageAsync(
                thread, said.MessageId!, new ChatMessage(ChatRole.Assistant, "Earlier"), "heard")
            .AsTask();
        await Task.Delay(200);
        Assert.False(replace.IsCompleted);

        client.Release.TrySetResult();
        await Task.WhenAll(turn, replace).WaitAsync(Timeout);
        var events = await runtime.SessionStore.CollectThreadEventsAsync(thread);
        var turnFinished = events!.OfType<ThreadExecutionFinishedEvent>().ElementAt(1);
        var replaced = Assert.Single(events!.OfType<ThreadMessageReplacedEvent>());
        Assert.True(replaced.ThreadSequenceNumber > turnFinished.ThreadSequenceNumber);
        Assert.Equal(
            ["assistant:Earlier", "user:hold", "assistant:ok"],
            (await MessagesAsync(runtime, thread)).Select(Describe));
    }

    private static Task<AgentRuntime> BuildAsync(IChatClient client, ISessionStore? store = null)
    {
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition);
        if (store is not null)
            builder.WithSessionStore(store);
        return builder
            .AddAgent(
                "replace",
                new AgentConfig
                {
                    Name = "replace",
                    Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
                },
                isDefault: true)
            .BuildAsync();
    }

    private static async Task<IReadOnlyList<ChatMessage>> MessagesAsync(AgentRuntime runtime, ThreadKey thread)
    {
        var projected = await runtime.SessionStore.ProjectThreadAsync(
            thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory);
        return Assert.IsType<Thread>(projected).Messages;
    }

    private static string Describe(ChatMessage message) => $"{message.Role.Value}:{message.Text}";

    /// <summary>Holds the first call until released; answers "ok".</summary>
    private sealed class GatedChatClient : IChatClient
    {
        private int _calls;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await EnterAsync(cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        private async Task EnterAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) != 1)
                return;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("gated", null, "test-model") : null;

        public void Dispose() { }
    }
}
