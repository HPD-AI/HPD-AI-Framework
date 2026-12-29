using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>AppendUserMessageAsync writes a user message nobody answers, as a queued execution of its own.</summary>
public sealed class AppendUserMessageTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Append_WritesTheMessage_CallsNoModel_RunsNoTurnHooks_AndTheNextTurnSeesIt()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("Done.");
        var hooks = new Hooks();
        await using var runtime = await BuildAsync(client, hooks: hooks);
        var thread = (await runtime.CreateSessionAsync()).Key;

        await runtime.AppendUserMessageAsync(thread, User("cancel my order", "m1")).AsTask().WaitAsync(Timeout);

        Assert.Empty(client.CapturedRequests);
        Assert.Equal(["input:AppendUserMessageInputEvent"], hooks.Calls);
        var message = Assert.Single(await MessagesAsync(runtime, thread));
        Assert.Equal(("m1", "user:cancel my order"), (message.MessageId, Describe(message)));
        var events = await runtime.SessionStore.CollectThreadEventsAsync(thread);
        Assert.Equal(
            Assert.Single(events!.OfType<ThreadExecutionStartedEvent>()).ThreadExecutionId,
            Assert.Single(events!.OfType<UserMessageEvent>()).ThreadExecutionId);
        Assert.Empty(events!.OfType<MessageTurnStartedEvent>());

        await runtime.RunAsync("And?", sessionId: thread.SessionId).WaitAsync(Timeout);
        Assert.Contains(Assert.Single(client.CapturedRequests), sent => sent.Text == "cancel my order");
    }

    [Fact]
    public async Task Append_WithAnIdTheThreadHas_WritesNothing_AndWithoutOneWritesAgain()
    {
        await using var runtime = await BuildAsync(new FakeChatClient());
        var thread = (await runtime.CreateSessionAsync()).Key;

        await Task.WhenAll(Enumerable.Range(0, 5).Select(i =>
            runtime.AppendUserMessageAsync(thread, User($"text {i}", "m1")).AsTask())).WaitAsync(Timeout);
        var first = Assert.Single(await MessagesAsync(runtime, thread)).Text;
        await runtime.AppendUserMessageAsync(thread, User("other text", "m1")).AsTask().WaitAsync(Timeout);
        Assert.Equal(first, Assert.Single(await MessagesAsync(runtime, thread)).Text);

        var same = User("again");
        await runtime.AppendUserMessageAsync(thread, same).AsTask().WaitAsync(Timeout);
        await runtime.AppendUserMessageAsync(thread, same).AsTask().WaitAsync(Timeout);
        var ids = (await MessagesAsync(runtime, thread)).Select(static message => message.MessageId).ToList();
        Assert.Equal(3, ids.Distinct().Count());
        Assert.DoesNotContain(ids, string.IsNullOrEmpty);
    }

    [Fact]
    public async Task Append_OnABusyThread_StaysQueuedWhenItsCallerStopsWaiting()
    {
        var client = new GatedChatClient();
        await using var runtime = await BuildAsync(client);
        var thread = (await runtime.CreateSessionAsync()).Key;
        var turn = runtime.RunAsync("hold", sessionId: thread.SessionId);
        await client.Entered.Task.WaitAsync(Timeout);

        using var impatient = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.AppendUserMessageAsync(
            thread, User("last words"), new AgentRunOptions { WhenBusy = AgentBusyBehavior.Reject }, null, impatient.Token).AsTask());
        Assert.DoesNotContain(await MessagesAsync(runtime, thread), message => message.Text == "last words");

        client.Release.TrySetResult();
        await turn.WaitAsync(Timeout);
        // Behind the turn; whatever is written now waits behind the message.
        await runtime.SayAsync(thread, "after").AsTask().WaitAsync(Timeout);
        Assert.Equal(
            ["user:hold", "assistant:ok", "user:last words", "assistant:after"],
            (await MessagesAsync(runtime, thread)).Select(Describe));

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runtime.AppendUserMessageAsync(thread, User("never"), cancellationToken: cancelled.Token).AsTask());
        Assert.DoesNotContain(await MessagesAsync(runtime, thread), message => message.Text == "never");
    }

    [Fact]
    public async Task Append_ThroughAChannel_HasItsSender_AndIsWrittenAfterTheChannelClosed()
    {
        var client = new GatedChatClient();
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(new ChannelKey("test", "ada"), new ChannelOptions());
        var thread = (await channel.ResolveAsync(null)).Thread;
        var sender = new ChannelParticipant("ada", "Ada");
        await channel.AppendUserMessageAsync(new ChannelInput { Sender = sender, Text = "first" }).AsTask().WaitAsync(Timeout);
        var turn = runtime.RunAsync("hold", thread.SessionId, thread.ThreadId);
        await client.Entered.Task.WaitAsync(Timeout);

        var append = channel.AppendUserMessageAsync(new ChannelInput { Sender = sender, Text = "last", MessageId = "m9" }).AsTask();
        await Task.Delay(200);
        await channel.CloseAsync("gone", TimeSpan.Zero);
        Assert.False(append.IsCompleted);
        client.Release.TrySetResult();
        await Task.WhenAll(turn, append).WaitAsync(Timeout);

        var messages = await MessagesAsync(runtime, thread);
        Assert.Equal(["user:first", "user:hold", "assistant:ok", "user:last"], messages.Select(Describe));
        Assert.Equal(("m9", "Ada", "ada"), (messages[3].MessageId, messages[3].AuthorName, messages[3].GetAuthorId()));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            channel.AppendUserMessageAsync(new ChannelInput { Sender = sender, Text = "late" }).AsTask());
    }

    [Fact]
    public async Task Append_AnInputHookCanChangeOrDropTheMessage()
    {
        var hooks = new Hooks
        {
            OnInput = context =>
            {
                if (context.Input is not AppendUserMessageInputEvent append)
                    return;
                if (append.Message.Text == "drop me")
                    context.CancelInput("blocked");
                else
                    context.ReplaceInput(append with { Message = User(append.Message.Text.Replace("4242", "****")) });
            }
        };
        await using var runtime = await BuildAsync(new FakeChatClient(), hooks: hooks);
        var thread = (await runtime.CreateSessionAsync()).Key;

        await runtime.AppendUserMessageAsync(thread, User("drop me")).AsTask().WaitAsync(Timeout);
        await runtime.AppendUserMessageAsync(thread, User("my card is 4242")).AsTask().WaitAsync(Timeout);

        Assert.Equal(["user:my card is ****"], (await MessagesAsync(runtime, thread)).Select(Describe));
    }

    [Fact]
    public async Task Append_KeepsItsId_WhenAHookBuildsANewMessageWithoutOne()
    {
        var hooks = new Hooks
        {
            OnInput = static context =>
            {
                if (context.Input is AppendUserMessageInputEvent append)
                    context.ReplaceInput(append with { Message = User("changed") });
            }
        };
        await using var runtime = await BuildAsync(new FakeChatClient(), hooks: hooks);
        var thread = (await runtime.CreateSessionAsync()).Key;

        await runtime.AppendUserMessageAsync(thread, User("text", "m1")).AsTask().WaitAsync(Timeout);
        await runtime.AppendUserMessageAsync(thread, User("text", "m1")).AsTask().WaitAsync(Timeout);

        var message = Assert.Single(await MessagesAsync(runtime, thread));
        Assert.Equal(("m1", "changed"), (message.MessageId, message.Text));
    }

    [Theory]
    [InlineData(PIIStrategy.Redact, true, "user:mail [EMAIL_REDACTED] now")]
    [InlineData(PIIStrategy.Mask, true, null)]
    [InlineData(PIIStrategy.Hash, true, null)]
    [InlineData(PIIStrategy.Block, true, "")]
    [InlineData(PIIStrategy.Block, false, "user:mail ada@example.com now")]
    public async Task Append_GoesThroughThePrivateDataFilter(PIIStrategy strategy, bool applyToInput, string? expected)
    {
        await using var runtime = await BuildAsync(
            new FakeChatClient(), hooks: new PIIMiddleware { EmailStrategy = strategy, ApplyToInput = applyToInput });
        var thread = (await runtime.CreateSessionAsync()).Key;
        var detected = new System.Collections.Concurrent.ConcurrentQueue<PIIDetectedEvent>();
        runtime.Subscribe<PIIDetectedEvent>(detected.Enqueue);
        var message = User("mail ada@example.com now", "m1");

        await runtime.AppendUserMessageAsync(thread, message).AsTask().WaitAsync(Timeout);

        Assert.Equal("mail ada@example.com now", message.Text);
        var saved = await MessagesAsync(runtime, thread);
        if (expected is "")
            Assert.Empty(saved);
        else
        {
            Assert.Equal("m1", Assert.Single(saved).MessageId);
            if (expected is not null)
                Assert.Equal(expected, Describe(saved[0]));
            else
                Assert.DoesNotContain("ada@example.com", saved[0].Text);
        }
        for (var i = 0; applyToInput && detected.IsEmpty && i < 200; i++)
            await Task.Delay(10);
        Assert.Equal(applyToInput ? [("Email", strategy)] : [], detected.Select(static found => (found.PIIType, found.Strategy)));
    }

    [Theory]
    [InlineData(PIIStrategy.Redact, null)]
    [InlineData(PIIStrategy.Redact, "")]
    [InlineData(PIIStrategy.Redact, "thinking")]
    [InlineData(PIIStrategy.Block, null)]
    [InlineData(PIIStrategy.Block, "")]
    [InlineData(PIIStrategy.Block, "thinking")]
    public async Task Append_FindsPrivateDataSplitOverTheMessagesTexts(PIIStrategy strategy, string? reasoningBetween)
    {
        await using var runtime = await BuildAsync(new FakeChatClient(), hooks: new PIIMiddleware { EmailStrategy = strategy });
        var thread = (await runtime.CreateSessionAsync()).Key;
        var message = new ChatMessage(ChatRole.User, [new TextContent("mail ada@"), new TextContent("example.com now")]) { MessageId = "m1" };
        if (reasoningBetween is not null)
            message.Contents.Insert(1, new TextReasoningContent(reasoningBetween));

        await runtime.AppendUserMessageAsync(thread, message).AsTask().WaitAsync(Timeout);

        Assert.Equal("mail ada@example.com now", message.Text);
        var saved = await MessagesAsync(runtime, thread);
        if (strategy is PIIStrategy.Block)
            Assert.Empty(saved);
        else
        {
            Assert.Equal("user:mail [EMAIL_REDACTED] now", Describe(Assert.Single(saved)));
            Assert.Equal(reasoningBetween is "thinking" ? 1 : 0, saved[0].Contents.OfType<TextReasoningContent>().Count());
        }
    }

    // Alone, the first part of the number reads as a phone number, which is only masked.
    [Theory]
    [InlineData(PIIStrategy.Block, "")]
    [InlineData(PIIStrategy.Block, "thinking")]
    [InlineData(PIIStrategy.Redact, "")]
    [InlineData(PIIStrategy.Redact, "thinking")]
    public async Task Append_FindsACardNumberSplitOverTexts_WhosePartIsAPhoneNumber(PIIStrategy strategy, string reasoningBetween)
    {
        await using var runtime = await BuildAsync(new FakeChatClient(), hooks: new PIIMiddleware { CreditCardStrategy = strategy });
        var thread = (await runtime.CreateSessionAsync()).Key;

        await runtime.AppendUserMessageAsync(thread, new ChatMessage(
            ChatRole.User,
            [new TextContent("pay 4111111"), new TextReasoningContent(reasoningBetween), new TextContent("111111111 or mail ada@example.com")]))
            .AsTask().WaitAsync(Timeout);

        var saved = await MessagesAsync(runtime, thread);
        if (strategy is PIIStrategy.Block)
            Assert.Empty(saved);
        else
            Assert.Equal("pay [CREDITCARD_REDACTED] or mail [EMAIL_REDACTED]", Assert.Single(saved).Text);
    }

    // The digits are private only because of what the text before them says.
    [Theory]
    [InlineData(PIIStrategy.Block)]
    [InlineData(PIIStrategy.Redact)]
    public async Task Append_FindsPrivateDataThatOnlyTheTextBeforeItShows(PIIStrategy strategy)
    {
        await using var runtime = await BuildAsync(
            new FakeChatClient(), hooks: new PIIMiddleware().AddCustomDetector("Pin", @"(?<=code is )\d{4}", strategy));
        var thread = (await runtime.CreateSessionAsync()).Key;

        await runtime.AppendUserMessageAsync(thread, new ChatMessage(
            ChatRole.User, [new TextContent("my code is "), new TextReasoningContent("thinking"), new TextContent("1234 now")]))
            .AsTask().WaitAsync(Timeout);

        var saved = await MessagesAsync(runtime, thread);
        if (strategy is PIIStrategy.Block)
            Assert.Empty(saved);
        else
            Assert.Equal("my code is [PIN_REDACTED] now", Assert.Single(saved).Text);
    }

    // The address found over both texts holds the card number: masked or let through as an address, it would show the number.
    [Theory]
    [InlineData(PIIStrategy.Mask, PIIStrategy.Redact)]
    [InlineData(PIIStrategy.Mask, PIIStrategy.Mask)]
    [InlineData(PIIStrategy.Allow, PIIStrategy.Redact)]
    public async Task Append_DoesNotShowACardNumberInsideAnAddressSplitOverTexts(PIIStrategy email, PIIStrategy card)
    {
        await using var runtime = await BuildAsync(
            new FakeChatClient(), hooks: new PIIMiddleware { EmailStrategy = email, CreditCardStrategy = card });
        var thread = (await runtime.CreateSessionAsync()).Key;

        await runtime.AppendUserMessageAsync(thread, new ChatMessage(
            ChatRole.User,
            [new TextContent("mail user@"), new TextReasoningContent("thinking"), new TextContent("4111111111111111.com now")]))
            .AsTask().WaitAsync(Timeout);

        Assert.Equal("mail [EMAIL_REDACTED] now", Assert.Single(await MessagesAsync(runtime, thread)).Text);
    }

    [Fact]
    public async Task Append_FindsPrivateDataInOneTextBesideReasoning_AndDoesNotJoinTextsOverAnImage()
    {
        await using var runtime = await BuildAsync(new FakeChatClient(), hooks: new PIIMiddleware { EmailStrategy = PIIStrategy.Redact });
        var thread = (await runtime.CreateSessionAsync()).Key;
        var image = new DataContent(new byte[] { 1 }, "image/png");

        // Joined, the first two messages' texts read ada@example.com1, which is no address.
        await runtime.AppendUserMessageAsync(thread, new ChatMessage(
            ChatRole.User, [new TextContent("ada@example.com"), new TextReasoningContent("thinking"), new TextContent("1")])).AsTask().WaitAsync(Timeout);
        await runtime.AppendUserMessageAsync(thread, new ChatMessage(
            ChatRole.User, [new TextContent("ada@example.com"), new TextReasoningContent("thinking"), new TextContent("1 or bob@"), new TextReasoningContent("more"), new TextContent("example.com")])).AsTask().WaitAsync(Timeout);
        await runtime.AppendUserMessageAsync(thread, new ChatMessage(
            ChatRole.User, [new TextContent("ada@"), image, new TextContent("example.com")])).AsTask().WaitAsync(Timeout);

        var saved = await MessagesAsync(runtime, thread);
        Assert.Equal("[EMAIL_REDACTED]1", saved[0].Text);
        Assert.Equal("[EMAIL_REDACTED]1 or [EMAIL_REDACTED]", saved[1].Text);
        Assert.Equal("ada@example.com", saved[2].Text);
    }

    [Fact]
    public async Task Append_OfAnythingButAUserMessageWithContent_OrToNoThread_IsRefused()
    {
        await using var runtime = await BuildAsync(new FakeChatClient());
        var thread = (await runtime.CreateSessionAsync()).Key;

        foreach (var wrong in new[]
                 {
                     new ChatMessage(ChatRole.Assistant, "x"), new ChatMessage(ChatRole.System, "x"),
                     new ChatMessage(ChatRole.Tool, "x"), new ChatMessage(ChatRole.User, " "), new ChatMessage(ChatRole.User, [])
                 })
            await Assert.ThrowsAsync<ArgumentException>(() => runtime.AppendUserMessageAsync(thread, wrong).AsTask());
        await Assert.ThrowsAsync<SessionNotFoundException>(() =>
            runtime.AppendUserMessageAsync(new ThreadKey(thread.SessionId, "missing"), User("x", "m1")).AsTask().WaitAsync(Timeout));
        Assert.Empty(await MessagesAsync(runtime, thread));
    }

    [Fact]
    public async Task Append_IsKeptAcrossARestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-agent-append-{Guid.NewGuid():N}");
        try
        {
            ThreadKey thread;
            await using (var runtime = await BuildAsync(new FakeChatClient(), new FileSessionStore(directory, TestEventApplication.Codec)))
            {
                thread = (await runtime.CreateSessionAsync()).Key;
                await runtime.AppendUserMessageAsync(thread, User("kept", "m1")).AsTask().WaitAsync(Timeout);
            }

            await using var restarted = await BuildAsync(new FakeChatClient(), new FileSessionStore(directory, TestEventApplication.Codec));
            await restarted.AppendUserMessageAsync(thread, User("kept", "m1")).AsTask().WaitAsync(Timeout);
            Assert.Equal(["user:kept"], (await MessagesAsync(restarted, thread)).Select(Describe));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    private static ChatMessage User(string text, string? id = null) => new(ChatRole.User, text) { MessageId = id };

    private static Task<AgentRuntime> BuildAsync(IChatClient client, ISessionStore? store = null, IAgentMiddleware? hooks = null)
    {
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition);
        if (store is not null)
            builder.WithSessionStore(store);
        if (hooks is not null)
            builder.WithMiddleware(hooks);
        return builder
            .AddAgent(
                "append",
                new AgentConfig
                {
                    Name = "append",
                    Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }
                },
                isDefault: true)
            .BuildAsync();
    }

    private static async Task<IReadOnlyList<ChatMessage>> MessagesAsync(AgentRuntime runtime, ThreadKey thread) =>
        Assert.IsType<Thread>(await runtime.SessionStore.ProjectThreadAsync(
            thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory)).Messages;

    private static string Describe(ChatMessage message) => $"{message.Role.Value}:{message.Text}";

    private sealed class Hooks : IAgentMiddleware
    {
        public List<string> Calls { get; } = [];

        public Action<BeforeInputContext>? OnInput { get; init; }

        public Task BeforeInputAsync(BeforeInputContext context, CancellationToken cancellationToken)
        {
            Calls.Add("input:" + context.Input.GetType().Name);
            OnInput?.Invoke(context);
            return Task.CompletedTask;
        }

        public Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
        {
            Calls.Add("turn");
            return Task.CompletedTask;
        }
    }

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
