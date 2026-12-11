using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>A user message keeps a caller-set MessageId, and may not reuse one its thread already holds.</summary>
public sealed class UserMessageIdTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task CallerSetMessageId_IsTheCommittedMessagesId()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("Hi.");
        await using var runtime = await BuildAsync(client);
        var session = (await runtime.CreateSessionAsync()).Key;

        await runtime.RunAsync(Message(session, "caption-1", "Hello")).Completion.WaitAsync(Timeout);

        var user = (await MessagesAsync(runtime, session)).Single(message => message.Role == ChatRole.User);
        Assert.Equal("caption-1", user.MessageId);
    }

    [Fact]
    public async Task MessageIdTheThreadHolds_IsRefusedAndNothingIsCommitted()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("Hi.");
        await using var runtime = await BuildAsync(client);
        var session = (await runtime.CreateSessionAsync()).Key;
        await runtime.RunAsync(Message(session, "caption-1", "Hello")).Completion.WaitAsync(Timeout);
        var before = (await runtime.SessionStore.CollectThreadEventsAsync(session))!.Count;

        var refused = await Assert.ThrowsAsync<ThreadMessageExistsException>(
            () => runtime.RunAsync(Message(session, "caption-1", "Hello again")).Completion.WaitAsync(Timeout));

        Assert.Equal("caption-1", refused.MessageId);
        Assert.Equal(session, refused.Thread);
        Assert.Equal(before, (await runtime.SessionStore.CollectThreadEventsAsync(session))!.Count);
        Assert.Single(client.CapturedRequests);
    }

    [Fact]
    public async Task MessageIdTheThreadHolds_IsRefusedWhenTheInputNamesNoThread()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("Hi.");
        await using var runtime = await BuildAsync(client);
        var session = (await runtime.CreateSessionAsync()).Key;
        await runtime.RunAsync(Message(session, "caption-1", "Hello")).Completion.WaitAsync(Timeout);

        await Assert.ThrowsAsync<ThreadMessageExistsException>(
            () => runtime.RunAsync(Message(session, "caption-1", "Again") with { ThreadId = null })
                .Completion.WaitAsync(Timeout));
    }

    [Fact]
    public async Task TwoMessagesOfOneInputWithTheSameId_AreRefused()
    {
        var client = new FakeChatClient();
        await using var runtime = await BuildAsync(client);
        var session = (await runtime.CreateSessionAsync()).Key;

        await Assert.ThrowsAsync<ThreadMessageExistsException>(() => runtime.RunAsync(new UserMessagesInputEvent
        {
            SessionId = session.SessionId,
            ThreadId = session.ThreadId,
            Messages =
            [
                new ChatMessage(ChatRole.User, "one") { MessageId = "same" },
                new ChatMessage(ChatRole.User, "two") { MessageId = "same" }
            ]
        }).Completion.WaitAsync(Timeout));

        Assert.Empty(client.CapturedRequests);
        Assert.Empty(await MessagesAsync(runtime, session));
    }

    [Fact]
    public async Task SameMessageIdOnAnotherThread_IsAccepted()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("Hi.");
        client.EnqueueTextResponse("Hi there.");
        await using var runtime = await BuildAsync(client);
        var session = (await runtime.CreateSessionAsync()).Key;
        await runtime.CreateThreadAsync(session.SessionId, "side");
        await runtime.RunAsync(Message(session, "caption-1", "Hello")).Completion.WaitAsync(Timeout);

        Assert.IsType<AgentInputResult.Completed>(
            await runtime.RunAsync(Message(session, "caption-1", "Hello", threadId: "side")).Completion.WaitAsync(Timeout));
    }

    [Fact]
    public async Task ResendWithTheSameClientInputId_IsStillADuplicate()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("Hi.");
        await using var runtime = await BuildAsync(client);
        var session = (await runtime.CreateSessionAsync()).Key;
        await runtime.RunAsync(Message(session, "caption-1", "Hello", clientInputId: "input-1")).Completion.WaitAsync(Timeout);

        var resend = runtime.RunAsync(Message(session, "caption-1", "Hello", clientInputId: "input-1"));

        var duplicate = Assert.IsType<AgentAdmission.Duplicate>(await resend.Started.WaitAsync(Timeout));
        Assert.Equal("input-1", duplicate.ClientInputId);
        Assert.IsType<AgentInputResult.NotRun>(await resend.Completion.WaitAsync(Timeout));
    }

    private static UserMessagesInputEvent Message(
        ThreadKey session,
        string messageId,
        string text,
        string? clientInputId = null,
        string? threadId = null) => new()
    {
        SessionId = session.SessionId,
        ThreadId = threadId ?? session.ThreadId,
        ClientInputId = clientInputId,
        Messages = [new ChatMessage(ChatRole.User, text) { MessageId = messageId }]
    };

    private static Task<AgentRuntime> BuildAsync(IChatClient client) =>
        new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(
                "ids",
                new AgentConfig
                {
                    Name = "ids",
                    Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
                },
                isDefault: true)
            .BuildAsync();

    private static async Task<IReadOnlyList<ChatMessage>> MessagesAsync(AgentRuntime runtime, ThreadKey session)
    {
        var thread = await runtime.SessionStore.ProjectThreadAsync(session.SessionId, session.ThreadId, ThreadProjectionPurpose.ThreadHistory);
        return thread?.Messages ?? [];
    }
}
