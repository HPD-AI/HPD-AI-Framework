using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HPD.Agent;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Workflows;
using HPD.Agent.Workflows.Config;
using HPD.Agent.Workflows.Serialization;
using Microsoft.Extensions.AI;
using Xunit.Abstractions;

namespace HPD.Agent.Workflows.Tests;

/// <summary>
/// Records how workflows behave before they move onto the runtime (proposal 051). Several of these behaviours are
/// defects or are deliberately changing. The change that alters one updates its test here.
/// </summary>
public sealed class CurrentBehaviorTests(ITestOutputHelper output)
{
    private readonly ConcurrentQueue<(string Node, string LastUserMessage)> _calls = new();

    // ── Node input and result ────────────────────────────────────────────────

    [Fact]
    public async Task NodeReceivesTheOriginalRequest_NotThePreviousNodesAnswer()
    {
        await using var workflow = await Chain(AgentWorkflow.Create()).BuildAsync();

        await workflow.RunAsync("the request");

        var write = _calls.Single(call => call.Node == "write");
        Assert.Equal("the request", write.LastUserMessage);
    }

    [Fact]
    public async Task ToolCallReturnsEveryNodesTextConcatenated()
    {
        var result = await MultiAgentRuntime.InvokeAsync(new MultiAgentRuntime.MultiAgentInvocationRequest
        {
            Name = "report",
            Input = "the request",
            WorkflowFactory = async () => await Chain(AgentWorkflow.Create()).BuildAsync()
        }, CancellationToken.None);

        Assert.Contains("research answer", result.Text);
        Assert.Contains("write answer", result.Text);
    }

    // ── Graph shape ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("a", "b")]
    [InlineData("b", "a")]
    public async Task LoopWithoutStart_BeginsWithTheNodeAddedFirst(string first, string second)
    {
        await using var workflow = await AgentWorkflow.Create()
            .WithMaxIterations(3)
            .AddAgent(first, Definition(first))
            .AddAgent(second, Definition(second))
            .From("a").To("b")
            .From("b").To("a").When(_ => false)
            .BuildAsync();

        await workflow.RunAsync("go");

        Assert.Equal(first, _calls.First().Node);
    }

    [Fact]
    public async Task NodeNothingLeadsTo_StillRunsWhenTheGraphHasALoop()
    {
        await using var workflow = await AgentWorkflow.Create()
            .WithMaxIterations(3)
            .AddAgent("a", Definition("a"))
            .AddAgent("b", Definition("b"))
            .AddAgent("orphan", Definition("orphan"))
            .From("START").To("a")
            .From("a").To("b")
            .From("b").To("a").When(_ => false)
            .BuildAsync();

        await workflow.RunAsync("go");

        Assert.Contains(_calls, call => call.Node == "orphan");
    }

    // ── Export and approval ──────────────────────────────────────────────────

    [Fact]
    public async Task ExportDropsPredicateEdgesAndApprovalsWithoutAnError()
    {
        await using var workflow = await AgentWorkflow.Create()
            .AddAgent("a", new AgentConfig { Name = "a" }, node => node.RequiresApproval("Go on?"))
            .AddAgent("b", new AgentConfig { Name = "b" })
            .From("START").To("a")
            .From("a").To("b").When(_ => false)
            .BuildAsync();

        var json = workflow.ExportConfigJson();
        output.WriteLine(json);

        Assert.DoesNotContain("Go on?", json);
        var config = MultiAgentConfigSerializer.Deserialize(json)!;
        var edge = Assert.Single(config.Edges, edge => edge.From == "a" && edge.To == "b");
        Assert.Null(edge.When);
    }

    [Fact]
    public async Task NodeApprovalCannotBeAnswered()
    {
        await using var workflow = await AgentWorkflow.Create()
            .AddAgent("a", Definition("a"), node => node.RequiresApproval("Go on?", timeout: TimeSpan.FromSeconds(1)))
            .BuildAsync();
        var coordinator = new WorkflowEventCoordinator();
        var answers = new List<WorkflowApprovalStatus>();

        await foreach (var evt in workflow.ExecuteStreamingAsync("go", coordinator, CancellationToken.None))
        {
            if (evt is WorkflowApprovalRequestedEvent request)
            {
                answers.Add(coordinator.Approve(request.RequestId).Status);
                answers.Add(workflow.Events.Approve(request.RequestId).Status);
            }
        }

        Assert.Equal([WorkflowApprovalStatus.NotFound, WorkflowApprovalStatus.NotFound], answers);
    }

    // ── Sessions and threads per conversation mode ───────────────────────────

    // Each expected entry is one session's threads; a generated per-run id inside a thread name is written as "*".
    public static TheoryData<MultiAgentConversationMode, string[]> Modes => new()
    {
        { MultiAgentConversationMode.None, ["main", "main"] },
        { MultiAgentConversationMode.SharedWorkflowThread, ["main, workflow"] },
        { MultiAgentConversationMode.ThreadPerAgent, ["main, workflow-agent-*-research, workflow-agent-*-write"] },
        { MultiAgentConversationMode.ForkThreadPerAgent, ["main, workflow, workflow-agent-*-research, workflow-agent-*-write"] }
    };

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task ConversationModeDecidesWhichSessionsAndThreadsARunCreates(
        MultiAgentConversationMode mode, string[] expected)
    {
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        await using var workflow = await Chain(AgentWorkflow.Create()
                .WithHost(new WorkflowHostBinding(null, CoreAgentEventComposition.Instance, store, new AgentSecurityRunConfig())))
            .WithConversation(new MultiAgentConversationConfig { Mode = mode })
            .BuildAsync();

        var result = await workflow.RunAsync("go");
        Assert.True(result.Success, result.Error);

        var shape = new List<string>();
        foreach (var sessionId in await store.ListSessionIdsAsync())
        {
            var threads = new List<string>();
            await foreach (var thread in store.ListThreadsAsync(sessionId, new ThreadListRequest()))
                threads.Add(thread.Key.ThreadId);
            var names = threads.Select(name => Regex.Replace(name, "[0-9a-f]{32}", "*"));
            shape.Add(string.Join(", ", names.Order(StringComparer.Ordinal)));
        }
        output.WriteLine($"{mode}: {string.Join(" | ", shape)}");

        Assert.Equal(expected, shape);
    }

    // ── Support ──────────────────────────────────────────────────────────────

    private MultiAgent Chain(MultiAgent builder)
    {
        builder.AddAgent("research", Definition("research"))
            .AddAgent("write", Definition("write"))
            .From("START").To("research")
            .From("research").To("write")
            .From("write").To("END");
        return builder;
    }

    private AgentConfig Definition(string name) => new()
    {
        Name = name,
        Clients = new AgentClientsConfig
        {
            Chat = new ChatClientConfig
            {
                Override = ClientOverride<IChatClient>.Borrow(new RecordingClient(name, _calls), "test", "local", "test.adapter")
            }
        }
    };

    private sealed class RecordingClient(string node, ConcurrentQueue<(string, string)> calls) : IChatClient
    {
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            calls.Enqueue((node, messages.Last(message => message.Role == ChatRole.User).Text));
            yield return new ChatResponseUpdate(ChatRole.Assistant, $"{node} answer")
                { MessageId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.Stop };
            await Task.CompletedTask;
        }
    }
}
