using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.SubAgents;

public sealed class SubAgentRunScopeTests
{
    [Fact]
    public async Task ASubAgentFollowsItsParentsEventRootAndLabels()
    {
        // One queue serves the parent and the child: both resolve the "test" provider to it.
        var client = new FakeChatClient();
        client.EnqueueToolCall("SubAgents", "call-subagent", new Dictionary<string, object?>
        {
            ["arguments"] = new Dictionary<string, object?>
            {
                ["request"] = new Dictionary<string, object?>
                {
                    ["action"] = "support_escalation",
                    ["input"] = "help with this order"
                }
            }
        });
        client.EnqueueToolCall("Parent", "report-1", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?> { ["action"] = "complete", ["report"] = "child handled it" }
        });
        client.EnqueueTextResponse("parent saw the report");

        await using var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithHostAutoApproval()
            .AddAgent("parent", new AgentConfig
            {
                Name = "Support Parent",
                MaxAgenticIterations = 5,
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            }.WithToolHarness<CatalogTestHarness>())
            .BuildAsync();
        var first = (await runtime.CreateSessionAsync()).Key;
        var session = first.SessionId;
        var root = new ThreadKey(session, (await runtime.CreateThreadAsync(session, "run-root")).ThreadId);
        await using var underRoot = runtime.Subscribe<AgentEvent>(
            root, AgentEventHierarchy.ThreadAndDescendants, new HPD.Events.EventInboxOptions { Capacity = 10_000 });

        await runtime.RunAsync(
            new UserMessagesInputEvent
            {
                Messages = [new ChatMessage(ChatRole.User, "Please escalate this.")],
                SessionId = session,
                ThreadId = first.ThreadId,
                RunConfig = new AgentRunConfig
                {
                    Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.AutoApprove }
                }
            },
            new AgentRunOptions
            {
                EventRoot = root,
                Labels = new Dictionary<string, string> { ["run"] = "one" }
            });

        var seen = new List<AgentEvent>();
        while (underRoot.Reader.TryRead(out var evt))
            seen.Add(evt);
        var childEvents = seen.Where(evt => evt.ThreadId != first.ThreadId && evt.ThreadId != "run-root").ToList();

        Assert.Contains(seen, evt => evt.ThreadId == first.ThreadId);
        Assert.NotEmpty(childEvents);
        Assert.Contains(childEvents, evt => evt is TextDeltaEvent or ToolCallStartEvent);
        Assert.All(
            childEvents.Where(evt => evt.ThreadExecutionId is not null),
            evt => Assert.Equal("one", evt.Labels?["run"]));
    }
}
