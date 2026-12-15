using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Middleware;

/// <summary>
/// Proposal 038 "Working history": BeforeIteration.Messages is the per-iteration provider projection;
/// ReplaceHistory replaces the history later iterations continue from; loop-created messages carry the turn id.
/// </summary>
public sealed class WorkingHistoryTests : AgentTestBase
{
    private const string TurnKey = "hpd.messageTurnId";

    private static AIFunction Echo() =>
        HPDAIFunctionFactory.Create((_, _, _) => Task.FromResult<object?>("echo-result"),
            new HPDAIFunctionFactoryOptions { Name = "Echo" });

    [Fact]
    public async Task ReplaceHistoryAtIterationZero_IsStillCompactedAtIterationOne()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Echo", "call-1");
        client.EnqueueTextResponse("done");
        var probe = new HistoryProbe { ReplaceAtIteration = 0 };

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client, [probe], tools: [Echo()]);
        await agent.RunAsync("original user input");

        Assert.Equal(2, client.CapturedRequests.Count);
        // Iteration 1 continues from the compacted history plus the loop's new assistant and tool messages.
        var second = client.CapturedRequests[1];
        Assert.Contains(second, m => m.Text == "COMPACTED");
        Assert.DoesNotContain(second, m => m.Text == "original user input");
        Assert.Contains(second.SelectMany(m => m.Contents), c => c is FunctionResultContent);
        Assert.Equal("COMPACTED", probe.HistoryAtIteration[1][0].Text);
    }

    [Fact]
    public async Task EditingMessages_AffectsOnlyTheCurrentIteration()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Echo", "call-1");
        client.EnqueueTextResponse("done");
        var probe = new HistoryProbe { ProjectAtIteration = 0 };

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client, [probe], tools: [Echo()]);
        await agent.RunAsync("original user input");

        Assert.Contains(client.CapturedRequests[0], m => m.Text == "PROJECTED");
        Assert.DoesNotContain(client.CapturedRequests[1], m => m.Text == "PROJECTED");
        Assert.Contains(client.CapturedRequests[1], m => m.Text == "original user input");
    }

    [Fact]
    public async Task LoopCreatedMessages_CarryTheMessageTurnId()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Echo", "call-1");
        client.EnqueueTextResponse("done");
        var probe = new HistoryProbe();

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client, [probe], tools: [Echo()]);
        var result = await agent.RunAsync("go");
        var turnId = result.Events.OfType<MessageTurnStartedEvent>().Single().MessageTurnId;

        var atSecond = probe.HistoryAtIteration[1];
        var assistant = Assert.Single(atSecond, m => m.Role == ChatRole.Assistant);
        var tool = Assert.Single(atSecond, m => m.Role == ChatRole.Tool);
        Assert.Equal(turnId, assistant.AdditionalProperties![TurnKey]);
        Assert.Equal(turnId, tool.AdditionalProperties![TurnKey]);
    }

    private sealed class HistoryProbe : IAgentMiddleware
    {
        public int? ReplaceAtIteration { get; init; }
        public int? ProjectAtIteration { get; init; }
        public Dictionary<int, List<ChatMessage>> HistoryAtIteration { get; } = [];

        public Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
        {
            if (context.Iteration == ReplaceAtIteration)
            {
                var compacted = new List<ChatMessage> { new(ChatRole.User, "COMPACTED") };
                context.ReplaceHistory(compacted);
                context.Messages.Clear();
                context.Messages.AddRange(compacted);
            }
            if (context.Iteration == ProjectAtIteration)
                context.Messages.Add(new ChatMessage(ChatRole.User, "PROJECTED"));
            HistoryAtIteration[context.Iteration] = [.. context.Messages];
            return Task.CompletedTask;
        }
    }
}
