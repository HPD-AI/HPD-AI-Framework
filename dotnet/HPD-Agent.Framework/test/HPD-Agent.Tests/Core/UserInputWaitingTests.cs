using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>A running function can tell that the user sent its turn a message (<see cref="FunctionExecutionContext.UserInputWaiting"/>).</summary>
public sealed class UserInputWaitingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AMessageThatJoinsTheTurnIsSeenByTheRunningFunctionUntilTheModelReadsIt()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Work", "call-1");
        client.EnqueueToolCall("Work", "call-2");
        client.EnqueueTextResponse("done");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<bool>();
        await using var runtime = await BuildAsync(client, async context =>
        {
            seen.Add(context.UserInputWaiting);
            entered.TrySetResult();
            await sent.Task.WaitAsync(Timeout);
            seen.Add(context.UserInputWaiting);
        });
        var thread = (await runtime.CreateSessionAsync()).Key;

        var turn = runtime.RunAsync(Message(thread, "go"));
        await entered.Task.WaitAsync(Timeout);
        Assert.IsType<AgentAdmission.Joined>(await runtime.RunAsync(Message(thread, "wait, not that one")).Started.WaitAsync(Timeout));
        sent.TrySetResult();
        await turn.Completion.WaitAsync(Timeout);

        // The second call runs after the model read the message.
        Assert.Equal([false, true, false, false], seen);
    }

    [Fact]
    public async Task ANotificationIsNotTheUser()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Work", "call-1");
        client.EnqueueTextResponse("done");
        var seen = new List<bool>();
        await using var runtime = await BuildAsync(client, context =>
        {
            seen.Add(context.UserInputWaiting);
            return Task.CompletedTask;
        }, new NotifiesBeforeTheCall());

        await runtime.RunAsync(Message((await runtime.CreateSessionAsync()).Key, "go")).Completion.WaitAsync(Timeout);

        Assert.Equal([false], seen);
        Assert.Contains(client.CapturedRequests[1], m => m.Contents.OfType<FunctionResultContent>().Any(r => r.Result?.ToString()?.Contains("a window opened") == true) || m.Text.Contains("a window opened"));
    }

    private static UserMessagesInputEvent Message(ThreadKey thread, string text) => new()
    {
        SessionId = thread.SessionId,
        ThreadId = thread.ThreadId,
        Messages = [new ChatMessage(ChatRole.User, text)]
    };

    private static async Task<AgentRuntime> BuildAsync(IChatClient client, Func<FunctionExecutionContext, Task> work, IAgentMiddleware? middleware = null)
    {
        var tool = HPDAIFunctionFactory.Create(
            async (_, context, _) => { await work(context); return "worked"; },
            new HPDAIFunctionFactoryOptions { Name = "Work", Description = "Works for a while." });
        var config = new AgentConfig { Name = "waiting", Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() } };
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client)).WithEventComposition(TestEventApplication.Composition);
        if (middleware is not null) builder.WithMiddleware(middleware);
        return await builder.AddAgent("waiting", config.WithNativeFunction(tool), isDefault: true).BuildAsync();
    }

    private sealed class NotifiesBeforeTheCall : IAgentMiddleware
    {
        public async Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken) =>
            await context.NotifyAsync(AgentNotificationSource.ForHarness("test", "work"), new ToolResultPayload(Text: "a window opened"),
                new AgentNotificationDelivery { WhenIdle = AgentNotificationWhenIdle.NextTurn });
    }
}
