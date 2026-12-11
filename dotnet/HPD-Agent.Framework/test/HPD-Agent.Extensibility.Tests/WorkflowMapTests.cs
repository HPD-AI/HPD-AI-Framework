using System.Collections.Concurrent;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Workflows;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Builders;
using HPD.Serialization;
using Microsoft.Extensions.AI;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>Answers from the last user message, so concurrent callers need no ordering.</summary>
public sealed class EchoClient(Func<string, string> answer) : IChatClient
{
    public ConcurrentQueue<(string Message, ChatOptions? Options)> Calls { get; } = new();

    public void Dispose() { }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("echo", null, "model") : null;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var message = messages.Last(candidate => candidate.Role == ChatRole.User).Text;
        Calls.Enqueue((message, options?.Clone()));
        yield return new ChatResponseUpdate(ChatRole.Assistant, answer(message))
            { MessageId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.Stop };
        await Task.CompletedTask;
    }
}

public sealed record Files(string[] Names);

public sealed class WorkflowMapTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private static AgentRuntimeBuilder Builder(params (string Name, IChatClient Client)[] agents)
    {
        var builder = new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowMapTests).Assembly.GetName().Name!);
        foreach (var (name, client) in agents)
        {
            builder.AddAgent(
                name,
                new AgentConfig { Name = name, SystemInstructions = name }.WithChatClient(client),
                isDefault: name == agents[0].Name);
        }

        return builder;
    }

    private static string Item(string message) => message[(message.IndexOf("[item]\n", StringComparison.Ordinal) + 7)..];

    private static EchoClient Lists() => new(_ => """{"names":["a.cs","b.cs","c.cs"]}""");

    private static EchoClient Reviews() => new(message => $"reviewed {Item(message)}");

    private static GraphDefinition Each(Action<AgentNodeSettings>? configure = null) => AgentWorkflow.Create("each")
        .AddAgent("item", "reviewer", configure)
        .Start("item")
        .Build();

    private static GraphBuilder Review(Action<AgentNodeSettings>? configure = null) => AgentWorkflow.Create("review")
        .AddAgent("research", "researcher", node => node.StructuredOutput<Files>(serializerOptions: Web))
        .AddMapNode("review", Each(configure), over: "$nodes.research.names")
        .AddAgent("write", "writer")
        .Start("research")
        .From("research").To("review").Done()
        .From("review").To("write").Done();

    [Fact]
    public async Task AMapRunsAnAgentForEachItem_AndTheNextNodeGetsEveryResult()
    {
        var reviewer = Reviews();
        var writer = new EchoClient(_ => "summary");
        await using var runtime = await Builder(("researcher", Lists()), ("reviewer", reviewer), ("writer", writer))
            .AddWorkflow("review", Review())
            .BuildAsync();
        var turns = new ConcurrentQueue<MessageTurnStartedEvent>();
        using var subscription = runtime.Subscribe<MessageTurnStartedEvent>(turns.Enqueue);

        var result = await runtime.RunWorkflowAsync("review", "Check these.", runConfigs:
            [
                new WorkflowRunConfig
                {
                    Target = WorkflowTarget.Node("review/item"),
                    Clients = { Chat = new ChatClientConfig { Temperature = 0.25 } }
                }
            ]).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("summary", result.Output);
        Assert.Equal(["a.cs", "b.cs", "c.cs"], reviewer.Calls.Select(call => Item(call.Message)).Order());
        Assert.All(reviewer.Calls, call => Assert.StartsWith("Check these.", call.Message));
        Assert.All(reviewer.Calls, call => Assert.Equal(0.25f, call.Options!.Temperature));
        var written = writer.Calls.Single();
        Assert.Null(written.Options!.Temperature);
        Assert.Contains("1. reviewed a.cs\n\n2. reviewed b.cs\n\n3. reviewed c.cs", written.Message);
        // Each item has a thread of its own.
        var items = result.Threads.Where(thread => thread.NodeId == "review/item").ToList();
        Assert.Equal(3, items.Select(thread => thread.ThreadId).Distinct().Count());
        while (turns.Count < 5)
            await Task.Delay(10).WaitAsync(Wait);
        Assert.Equal(["0", "1", "2"], turns
            .Where(turn => turn.Labels!["workflow.node"] == "review/item")
            .Select(turn => turn.Labels!["workflow.item"])
            .Order());
    }

    [Fact]
    public async Task ThreadsInsideAMapAreDeletedWhenAsked_AndItemsCanNeedApproval()
    {
        await using var runtime = await Builder(
                ("researcher", Lists()), ("reviewer", Reviews()), ("writer", new EchoClient(_ => "summary")))
            .AddWorkflow("review", Review(node => node
                .UseOwnThread(ThreadRetention.DeleteAfterRun)
                .RequiresApproval()))
            .BuildAsync();
        var asked = new ConcurrentQueue<string?>();
        using var subscription = runtime.Subscribe<WorkflowApprovalRequestedEvent>(async request =>
        {
            asked.Enqueue(request.AgentId);
            await runtime.RunAsync(request.Approve());
        });
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;

        var result = await runtime.RunWorkflowAsync("review", "go", sessionId).Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal(["review/item", "review/item", "review/item"], asked);
        var threads = new List<string>();
        await foreach (var thread in runtime.SessionStore.ListThreadsAsync(sessionId, new ThreadListRequest()))
            threads.Add(thread.Key.ThreadId);
        Assert.DoesNotContain(threads, id => id.StartsWith("wf.review.review.item", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(MapErrorMode.FailFast)]
    [InlineData(MapErrorMode.ContinueOmitFailures)]
    public async Task OneFailingItemFailsTheRun_UnlessTheMapSaysToContinue(MapErrorMode mode)
    {
        var reviewer = new EchoClient(message => Item(message) == "b.cs"
            ? throw new InvalidOperationException("cannot read b.cs")
            : $"reviewed {Item(message)}");
        var writer = new EchoClient(_ => "summary");
        await using var runtime = await Builder(("researcher", Lists()), ("reviewer", reviewer), ("writer", writer))
            .AddWorkflow("review", AgentWorkflow.Create("review")
                .AddAgent("research", "researcher", node => node.StructuredOutput<Files>(serializerOptions: Web))
                .AddMapNode("review", Each(), over: "$nodes.research.names",
                    configure: node => node.WithMap(Each(), "$nodes.research.names", onError: mode))
                .AddAgent("write", "writer")
                .Start("research")
                .From("research").To("review").Done()
                .From("review").To("write").Done())
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("review", "go").Completion.WaitAsync(Wait);

        if (mode == MapErrorMode.FailFast)
        {
            Assert.Equal(WorkflowOutcome.Failed, result.Outcome);
            Assert.Contains("cannot read b.cs", result.Error);
            Assert.Empty(writer.Calls);
        }
        else
        {
            Assert.Contains("1. reviewed a.cs\n\n2. reviewed c.cs", writer.Calls.Single().Message);
        }
    }

    [Fact]
    public async Task ASubGraphRunsItsAgents_AndPassesItsAnswerOn()
    {
        var first = new EchoClient(_ => "drafted");
        var second = new EchoClient(_ => "polished");
        var last = new EchoClient(_ => "sent");
        var inner = AgentWorkflow.Create("edit")
            .AddAgent("draft", "drafter")
            .AddAgent("polish", "polisher", node => node.UseOwnThread(ThreadRetention.Reuse))
            .Start("draft")
            .From("draft").To("polish").Done()
            .Build();
        await using var runtime = await Builder(
                ("researcher", new EchoClient(_ => "facts")), ("drafter", first), ("polisher", second), ("sender", last))
            .AddWorkflow("post", AgentWorkflow.Create("post")
                .AddAgent("research", "researcher")
                .AddSubGraphNode("edit", "edit", inner)
                .AddAgent("send", "sender")
                .Start("research")
                .From("research").To("edit").Done()
                .From("edit").To("send").Done())
            .BuildAsync();
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;

        var result = await runtime.RunWorkflowAsync("post", "Write.", sessionId).Completion.WaitAsync(Wait);
        var again = await runtime.RunWorkflowAsync("post", "Again.", sessionId).Completion.WaitAsync(Wait);

        Assert.True(result.Success && again.Success, result.Error ?? again.Error);
        Assert.Equal("Write.\n\n[research]\nfacts", first.Calls.First().Message);
        Assert.Equal("Write.\n\n[draft]\ndrafted", second.Calls.First().Message);
        Assert.Equal("Write.\n\n[edit]\npolished", last.Calls.First().Message);
        Assert.Equal(
            "wf.post.edit.polish",
            again.Threads.Single(thread => thread.NodeId == "edit/polish").ThreadId);
    }

    [Fact]
    public async Task AWorkflowFileWritesAMapInShortForm()
    {
        var config = GraphConfigSerializer.DeserializeConfig(
            """
            graphId: review
            name: review
            start: [research]
            nodes:
              research:
                agentId: researcher
                output: { type: object, properties: { names: { type: array, items: { type: string } } } }
              review:
                map: { over: $nodes.research.names, each: { agentId: reviewer }, maxParallel: 1 }
            edges:
              - { from: research, to: review }
            """,
            HpdConfigFormat.Yaml,
            new GraphDocumentOptions { NodeKinds = [new AgentNodeKind()] })!;
        var reviewer = Reviews();
        await using var runtime = await Builder(("researcher", Lists()), ("reviewer", reviewer))
            .AddWorkflow("review", config)
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("review", "go").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal(3, reviewer.Calls.Count);
        Assert.Equal("1. reviewed a.cs\n\n2. reviewed b.cs\n\n3. reviewed c.cs", result.Output);
    }

    [Fact]
    public async Task ATemplateSaysWhatAnAgentReceives()
    {
        var writer = new EchoClient(_ => "the draft");
        var reviewer = new EchoClient(_ => "looks good");
        var sender = new EchoClient(_ => "sent");
        await using var runtime = await Builder(
                ("researcher", new EchoClient(_ => "three facts")), ("writer", writer),
                ("reviewer", reviewer), ("sender", sender))
            .AddWorkflow("post", AgentWorkflow.Create("post")
                .AddAgent("research", "researcher")
                .AddAgent("write", "writer", node => node.WithoutRequest())
                .AddAgent("review", "reviewer", node => node.WithInput(
                    "Check this:\n{{write}}\nagainst:\n{{ research }}\nfor: {{$input.request}}"))
                .AddAgent("send", "sender")
                .Start("research")
                .From("research").To("write").Done()
                .From("write").To("review").Done()
                .From("review").To("send").Done())
            .BuildAsync();

        var result = await runtime.RunWorkflowAsync("post", "the outage").Completion.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("[research]\nthree facts", writer.Calls.Single().Message);
        Assert.Equal(
            "Check this:\nthe draft\nagainst:\nthree facts\nfor: the outage", reviewer.Calls.Single().Message);
        Assert.Equal("the outage\n\n[review]\nlooks good", sender.Calls.Single().Message);
    }

    [Fact]
    public async Task ATemplateIsRenderedAgainOnEachPassOfALoop_AndFromAFileInsideAMap()
    {
        var drafts = 0;
        var writer = new EchoClient(_ => $"draft {Interlocked.Increment(ref drafts)}");
        var passes = 0;
        var reviewer = new EchoClient(_ => Interlocked.Increment(ref passes) == 1 ? "revise: shorter" : "approved");
        await using (var runtime = await Builder(("writer", writer), ("reviewer", reviewer))
            .AddWorkflow("loop", AgentWorkflow.Create("loop")
                .AddAgent("write", "writer", node => node.WithInput("{{$input.request}} (feedback: {{review}})"))
                .AddAgent("review", "reviewer")
                .Start("write")
                .Output("write")
                .From("write").To("review").Done()
                .From("review").To("write").WhenContains("answer", "revise").Done())
            .BuildAsync())
        {
            var result = await runtime.RunWorkflowAsync("loop", "Write.").Completion.WaitAsync(Wait);
            Assert.True(result.Success, result.Error);
        }

        Assert.Equal(
            ["Write. (feedback: )", "Write. (feedback: revise: shorter)"], writer.Calls.Select(call => call.Message));

        var config = GraphConfigSerializer.DeserializeConfig(
            """
            graphId: review
            name: review
            start: [research]
            nodes:
              research:
                agentId: researcher
                output: { type: object, properties: { names: { type: array, items: { type: string } } } }
              review:
                map:
                  over: $nodes.research.names
                  each: { agentId: reviewer, includeRequest: false, inputTemplate: "File {{$input.item}} of {{$input.request}}" }
                  maxParallel: 1
            edges:
              - { from: research, to: review }
            """,
            HpdConfigFormat.Yaml,
            new GraphDocumentOptions { NodeKinds = [new AgentNodeKind()] })!;
        var each = new EchoClient(_ => "ok");
        await using var mapped = await Builder(("researcher", Lists()), ("reviewer", each))
            .AddWorkflow("review", config)
            .BuildAsync();

        var run = await mapped.RunWorkflowAsync("review", "the release").Completion.WaitAsync(Wait);

        Assert.True(run.Success, run.Error);
        Assert.Equal(
            ["File a.cs of the release", "File b.cs of the release", "File c.cs of the release"],
            each.Calls.Select(call => call.Message));
    }

    [Fact]
    public async Task ATemplateThatNamesNoEarlierNodeStopsTheBuild()
    {
        var error = await Assert.ThrowsAsync<WorkflowInvalidException>(() => Builder(("writer", new EchoClient(_ => "x")))
            .AddWorkflow("w", AgentWorkflow.Create("w")
                .AddAgent("research", "writer")
                .AddAgent("write", "writer", node => node.WithInput("{{reserch}}"))
                .Start("research")
                .From("research").To("write").Done())
            .BuildAsync());

        Assert.Contains("which is not a node. Did you mean 'research'?", error.Message);
    }

    [Fact]
    public async Task BrokenInnerGraphsStopTheRuntimeFromBuilding()
    {
        async Task<string> Error(GraphDefinition inner, bool map = true)
        {
            var workflow = AgentWorkflow.Create("w").AddAgent("a", "writer");
            if (map)
                workflow.AddMapNode("m", inner, over: "$nodes.a.names");
            else
                workflow.AddSubGraphNode("m", "m", inner);
            workflow.Start("a").From("a").To("m").Done();
            return (await Assert.ThrowsAsync<WorkflowInvalidException>(
                () => Builder(("writer", new EchoClient(_ => "x"))).AddWorkflow("w", workflow).BuildAsync())).Message;
        }

        GraphDefinition Inner(Action<AgentNodeSettings>? configure, string agent = "writer") =>
            AgentWorkflow.Create("i").AddAgent("item", agent, configure).Start("item").Build();

        Assert.Contains("cannot be reused", await Error(Inner(node => node.UseOwnThread(ThreadRetention.Reuse))));
        Assert.Contains("none can be shared", await Error(Inner(node => node.UseThread("floor"))));
        Assert.Contains("Node 'm/item': there is no agent 'ghost'", await Error(Inner(null, "ghost")));
        Assert.Contains("Node 'm/item': there is no agent 'ghost'", await Error(Inner(null, "ghost"), map: false));
        Assert.Contains("name a registered agent", await Error(AgentWorkflow.Create("i")
            .AddAgent("item", new AgentConfig { Name = "inline" })
            .Start("item")
            .Build()));
    }
}

public sealed class WorkflowEventDeliveryTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private sealed class Items(int count) : HPD.Graph.Abstractions.Handlers.IGraphNodeHandler<HPD.Graph.Core.Context.GraphContext>
    {
        public string HandlerName => "items";

        public Task<HPD.Graph.Abstractions.Execution.NodeExecutionResult> ExecuteAsync(
            HPD.Graph.Core.Context.GraphContext context,
            HPD.Graph.Abstractions.Handlers.HandlerInputs inputs,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<HPD.Graph.Abstractions.Execution.NodeExecutionResult>(
                HPD.Graph.Abstractions.Execution.NodeExecutionResult.Success.Single(
                    new Dictionary<string, object> { ["names"] = Enumerable.Range(0, count).Select(i => (object)$"{i}").ToList() },
                    TimeSpan.Zero,
                    new HPD.Graph.Abstractions.Execution.NodeExecutionMetadata()));
    }

    private static AgentRuntimeBuilder Builder() => new AgentRuntimeBuilder()
        .WithEventApplicationIdentity(typeof(WorkflowEventDeliveryTests).Assembly.GetName().Name!);

    [Fact]
    public async Task ASlowReaderLosesNoWorkflowEvent()
    {
        const int items = 600;
        var each = AgentWorkflow.Create("each")
            .AddAgent("item", "worker", node => node.WithInput("{{$input.item}}"))
            .Start("item")
            .Build();
        await using var runtime = await Builder()
            .AddAgent("worker", new AgentConfig { Name = "worker" }.WithChatClient(new EchoClient(_ => "ok")))
            .AddWorkflowHandler(new Items(items))
            .AddWorkflow("many", AgentWorkflow.Create("many")
                .AddHandlerNode("list", "list", "items")
                .AddMapNode("each", each, over: "names", maxParallel: 16)
                .Start("list")
                .From("list").To("each").Done())
            .BuildAsync();
        // Far smaller than the run produces, and read slowly: the run has to wait for the reader.
        await using var inbox = runtime.Subscribe<AgentEvent>(new HPD.Events.EventInboxOptions { Capacity = 4 });
        var seen = new List<AgentEvent>();
        var reading = Task.Run(async () =>
        {
            await foreach (var evt in inbox.Reader.ReadAllAsync())
            {
                if (evt.GetType().Namespace == "HPD.Agent.Workflows")
                    seen.Add(evt);
                if (seen.Count % 200 == 1)
                    await Task.Delay(20);
                if (evt is WorkflowCompletedEvent)
                    return;
            }
        });

        var result = await runtime.RunWorkflowAsync("many", "go").Completion.WaitAsync(Wait);
        await reading.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        // The code step and the map report their own start and end, as every item's agent does.
        Assert.Equal(items + 2, seen.OfType<WorkflowAgentStartedEvent>().Count());
        Assert.Equal(items + 2, seen.OfType<WorkflowAgentCompletedEvent>().Count());
        Assert.Equal(1, seen.OfType<WorkflowStartedEvent>().Count());
        Assert.IsType<WorkflowCompletedEvent>(seen[^1]);
        Assert.Contains(seen.OfType<WorkflowEdgeTraversedEvent>(),
            edge => edge.FromNodeId == "list" && edge.ToNodeId == "each");
    }

    [Fact]
    public async Task SkippedStepsAndInnerNodesAreReportedByPath()
    {
        var inner = AgentWorkflow.Create("inner")
            .AddHandlerNode("list", "list", "items")
            .Start("list")
            .Build();
        await using var runtime = await Builder()
            .AddAgent("worker", new AgentConfig { Name = "worker" }.WithChatClient(new EchoClient(_ => "no")))
            .AddWorkflowHandler(new Items(1))
            .AddWorkflow("skip", AgentWorkflow.Create("skip")
                .AddAgent("check", "worker")
                .AddAgent("publish", "worker")
                .AddSubGraphNode("sub", "sub", inner)
                .Start("check")
                .Output("sub")
                .From("check").To("publish").WhenContains("answer", "yes").Done()
                .From("check").To("sub").Done())
            .BuildAsync();
        var events = new System.Collections.Concurrent.ConcurrentQueue<AgentEvent>();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = runtime.Subscribe<AgentEvent>(evt =>
        {
            events.Enqueue(evt);
            if (evt is WorkflowCompletedEvent)
                finished.TrySetResult();
        });

        var result = await runtime.RunWorkflowAsync("skip", "go").Completion.WaitAsync(Wait);
        await finished.Task.WaitAsync(Wait);

        Assert.True(result.Success, result.Error);
        Assert.Equal("publish", Assert.Single(events.OfType<WorkflowAgentSkippedEvent>()).AgentId);
        var step = Assert.Single(events.OfType<WorkflowAgentStartedEvent>(), evt => evt.AgentId == "sub/list");
        Assert.Equal("sub/list", step.Labels!["workflow.node"]);
        Assert.NotEmpty(events.OfType<WorkflowLayerStartedEvent>());
    }
}
