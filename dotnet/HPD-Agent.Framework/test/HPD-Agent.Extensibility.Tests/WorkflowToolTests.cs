using System.Collections.Concurrent;
using HPD.Agent;
using HPD.Agent.Workflows;
using HPD.Graph.Core.Builders;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

public sealed class ReportHarness
{
    [Workflow("Researches a topic and writes about it.")]
    public static GraphBuilder Report() => AgentWorkflow.Create("report")
        .AddAgent("research", "researcher")
        .AddAgent("write", "writer", node => node.UseOwnThread(ThreadRetention.Reuse))
        .Start("research")
        .From("research").To("write").Done();
}

public sealed class BackgroundHarness
{
    [Workflow("Works while the caller carries on.", InvocationModePolicy = AgentInvocationModePolicy.BackgroundOnly)]
    public static WorkflowRef Slow() => WorkflowRef.FromId("one");
}

public sealed class NamedHarness
{
    [Workflow("Runs the registered workflow.", Name = "triage")]
    public async Task<WorkflowRef> Registered()
    {
        await Task.Yield();
        return WorkflowRef.FromId("one");
    }
}

/// <summary>Calls the tool whenever it has no result yet, however deeply it is nested.</summary>
public sealed class AlwaysCallsClient(string tool) : IChatClient
{
    private int _calls;

    public ConcurrentQueue<string> Results { get; } = new();

    public int Calls => _calls;

    public void Dispose() { }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("nest", null, "model") : null;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var number = Interlocked.Increment(ref _calls);
        if (number > 40)
            throw new InvalidOperationException("Nothing stopped the nesting.");
        var result = messages.Last().Contents.OfType<FunctionResultContent>().FirstOrDefault();
        if (result is not null)
            Results.Enqueue(result.Result?.ToString() ?? string.Empty);
        yield return new ChatResponseUpdate(
            ChatRole.Assistant,
            result is null
                ? [new FunctionCallContent($"call-{number}", tool, new Dictionary<string, object?> { ["input"] = "deeper" })]
                : [new TextContent("done")])
            { MessageId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.Stop };
        await Task.CompletedTask;
    }
}

public sealed class WorkflowToolTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static AgentRuntimeBuilder Builder(AgentConfig lead, params (string Name, IChatClient Client)[] agents)
    {
        var builder = new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowToolTests).Assembly.GetName().Name!)
            .WithPermissions()
            .AddAgent("lead", lead, isDefault: true);
        foreach (var (name, client) in agents)
            builder.AddAgent(name, new AgentConfig { Name = name, SystemInstructions = name }.WithChatClient(client));
        return builder;
    }

    private static AgentConfig Lead<THarness>(IChatClient client) where THarness : class =>
        new AgentConfig { Name = "lead", SystemInstructions = "Lead." }
            .WithChatClient(client)
            .WithToolHarness<THarness>();

    // The lead calls the tool on its first turn of the model, then answers.
    private static ContentClient Calls(string tool, string answer = "done") => new(call => call % 2 == 0
        ? [new FunctionCallContent($"call-{call}", tool, new Dictionary<string, object?> { ["input"] = "the outage" })]
        : [new TextContent(answer)]);

    private static async Task<AgentTurnResult> Ask(AgentRuntime runtime, string sessionId) =>
        await runtime.RunAsync(
            "Write the report.",
            sessionId,
            runConfig: new AgentRunConfig
            {
                Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove }
            }).WaitAsync(Wait);

    private static string ToolResult(ModelCall call) => call.Messages
        .SelectMany(message => message.Contents)
        .OfType<FunctionResultContent>()
        .Last().Result!.ToString()!;

    [Fact]
    public async Task AHarnessWorkflowRunsAsATool_InTheCallersSession()
    {
        var lead = Calls("Report");
        var researcher = ContentClient.Text("three facts");
        var writer = ContentClient.Text("the report");
        await using var runtime = await Builder(
                Lead<ReportHarness>(lead), ("researcher", researcher), ("writer", writer))
            .BuildAsync();
        var caller = (await runtime.CreateSessionAsync()).Key;
        var sessionId = caller.SessionId;
        var seen = new ConcurrentQueue<AgentEvent>();
        var finished = new TaskCompletionSource();
        using var subscription = runtime.Subscribe<AgentEvent>(
            caller,
            AgentEventHierarchy.ThreadAndDescendants,
            evt =>
            {
                seen.Enqueue(evt);
                if (evt is WorkflowCompletedEvent)
                    finished.TrySetResult();
            });

        var turn = await Ask(runtime, sessionId);
        await finished.Task.WaitAsync(Wait);

        Assert.Equal("done", turn.Text);
        Assert.Contains("Report", lead.Calls.First().Tools);
        Assert.Equal("the outage", researcher.Calls.Single().Messages[^1].Text);
        Assert.Equal("the report", ToolResult(lead.Calls.ElementAt(1)));
        // The node agents' turns are seen under the caller's thread.
        var nodes = seen.OfType<MessageTurnStartedEvent>()
            .Where(evt => evt.Labels?.ContainsKey("workflow.node") == true)
            .Select(evt => evt.Labels!["workflow.node"])
            .ToList();
        Assert.Equal(["research", "write"], nodes);

        var again = await Ask(runtime, sessionId);

        Assert.Equal("done", again.Text);
        // Only a reused thread carries over between calls.
        Assert.Single(researcher.Calls.ElementAt(1).Messages.Where(message => message.Role == ChatRole.User));
        Assert.Equal(2, writer.Calls.ElementAt(1).Messages.Count(message => message.Role == ChatRole.User));
    }

    [Fact]
    public async Task AToolCanNameARegisteredWorkflow_AndAFailureReachesTheCaller()
    {
        var lead = Calls("triage", "noted");
        var broken = new ContentClient(_ => throw new InvalidOperationException("model is down"));
        await using var runtime = await Builder(Lead<NamedHarness>(lead), ("worker", broken))
            .AddWorkflow("one", AgentWorkflow.Create("one").AddAgent("work", "worker").Start("work"))
            .BuildAsync();

        var turn = await Ask(runtime, (await runtime.CreateSessionAsync()).SessionId);

        Assert.Equal("noted", turn.Text);
        Assert.Contains("model is down", ToolResult(lead.Calls.ElementAt(1)));
    }

    [Fact]
    public async Task AWorkflowThatKeepsCallingItself_Stops()
    {
        var researcher = new AlwaysCallsClient("Report");
        var writer = ContentClient.Text("written");
        await using var runtime = await Builder(Lead<ReportHarness>(Calls("Report")), ("writer", writer))
            .AddAgent("researcher", new AgentConfig { Name = "researcher" }
                .WithChatClient(researcher)
                .WithToolHarness<ReportHarness>())
            .BuildAsync();

        var caller = (await runtime.CreateSessionAsync()).Key;
        var sessionId = caller.SessionId;
        // The agents inside a workflow ask for themselves; the caller sees the request beneath its own thread.
        var asked = new ConcurrentQueue<PermissionRequestEvent>();
        using var subscription = runtime.Subscribe<PermissionRequestEvent>(
            caller,
            AgentEventHierarchy.ThreadAndDescendants,
            async request =>
            {
                asked.Enqueue(request);
                await runtime.RunAsync(new RespondInputEvent
                {
                    Response = new PermissionResponseEvent(request.RequestId, request.SourceName, "allow_once")
                });
            });

        var turn = await Ask(runtime, sessionId);

        Assert.Equal("done", turn.Text);
        Assert.NotEmpty(asked);
        // Four levels of the workflow run, each calling the model twice, and a fifth is refused.
        Assert.Equal(8, researcher.Calls);
        Assert.Contains(researcher.Results, result => result.Contains("4 deep", StringComparison.Ordinal));
        // Every level asked, and the caller saw each of them.
        Assert.Equal(4, asked.Count);
    }

    private static Task<AgentTurnResult> Ask(
        AgentRuntime runtime, string sessionId, params WorkflowRunConfig[] overrides) =>
        runtime.RunAsync(
            "Write the report.",
            sessionId,
            runConfig: new AgentRunConfig
            {
                Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove },
                // The caller's own settings stay with the caller.
                Clients = new ClientsSettings { Chat = new ChatClientSettings { TopP = 0.9 } },
                FeatureRunConfigs = overrides
            }).WaitAsync(Wait);

    [Fact]
    public async Task AnOrdinaryRunCanOverrideAHarnessWorkflow()
    {
        var lead = Calls("Report");
        var researcher = ContentClient.Text("facts");
        var writer = ContentClient.Text("report");
        await using var runtime = await Builder(
                Lead<ReportHarness>(lead), ("researcher", researcher), ("writer", writer))
            .BuildAsync();
        var report = WorkflowSelector.Declared<ReportHarness>(nameof(ReportHarness.Report));

        var turn = await Ask(
            runtime,
            (await runtime.CreateSessionAsync()).SessionId,
            new WorkflowRunConfig { Clients = new ClientsSettings { Chat = new ChatClientSettings { Temperature = 0.1, Seed = 1 } } },
            new WorkflowRunConfig
            {
                Workflow = report,
                Clients = new ClientsSettings { Chat = new ChatClientSettings { Seed = 2 } }
            },
            new WorkflowRunConfig
            {
                Workflow = report,
                Target = WorkflowTarget.Node("write"),
                Clients = new ClientsSettings { Chat = new ChatClientSettings { ModelName = "bigger", Seed = 3 } },
                SystemInstructions = new SystemInstructionsSettings { Append = "In French." }
            },
            // Names a node this workflow lacks; for all workflows, so it is simply not used here.
            new WorkflowRunConfig { Target = WorkflowTarget.Node("elsewhere"), Clients = new ClientsSettings { Chat = new ChatClientSettings { Seed = 9 } } });

        Assert.Equal("done", turn.Text);
        var research = researcher.Calls.Single().Options!;
        Assert.Equal(0.1f, research.Temperature);
        Assert.Equal(2, research.Seed);
        Assert.Null(research.TopP);
        var write = writer.Calls.Single();
        Assert.Equal("bigger", write.Options!.ModelId);
        Assert.Equal(3, write.Options.Seed);
        Assert.Equal(0.1f, write.Options.Temperature);
        Assert.Contains("In French.", write.Instructions);
        // None of it applies to the caller.
        Assert.All(lead.Calls, call => Assert.Null(call.Options!.Temperature));
    }

    [Fact]
    public async Task OverridesReachWorkflowsNestedInside_AndCanApproveForThem()
    {
        var researcher = new AlwaysCallsClient("Report");
        await using var runtime = await Builder(
                Lead<ReportHarness>(Calls("Report")), ("writer", ContentClient.Text("written")))
            .AddAgent("researcher", new AgentConfig { Name = "researcher" }
                .WithChatClient(researcher)
                .WithToolHarness<ReportHarness>())
            .BuildAsync();
        var caller = (await runtime.CreateSessionAsync()).Key;
        var sessionId = caller.SessionId;
        var asked = new ConcurrentQueue<PermissionRequestEvent>();
        using var subscription = runtime.Subscribe<PermissionRequestEvent>(
            caller, AgentEventHierarchy.ThreadAndDescendants, asked.Enqueue);

        // Security is set per node, never for every node: each nested workflow's two agents are named.
        var turn = await Ask(
            runtime,
            sessionId,
            new WorkflowRunConfig
            {
                Target = WorkflowTarget.Node("research"),
                Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove }
            },
            new WorkflowRunConfig
            {
                Target = WorkflowTarget.Node("write"),
                Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove }
            });

        Assert.Equal("done", turn.Text);
        Assert.Empty(asked);
        Assert.Equal(8, researcher.Calls);
    }

    [Fact]
    public async Task AnOverrideCanNameARegisteredWorkflow_AndMistakesAreReported()
    {
        var lead = Calls("triage", "noted");
        var worker = ContentClient.Text("worked");
        await using var runtime = await Builder(Lead<NamedHarness>(lead), ("worker", worker))
            .AddWorkflow("one", AgentWorkflow.Create("one").AddAgent("work", "worker").Start("work"))
            .BuildAsync();
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;

        await Ask(runtime, sessionId, new WorkflowRunConfig
        {
            Workflow = WorkflowSelector.Registered("one"),
            Clients = new ClientsSettings { Chat = new ChatClientSettings { Temperature = 0.7 } }
        });
        Assert.Equal(0.7f, worker.Calls.Single().Options!.Temperature);

        await Ask(runtime, sessionId, new WorkflowRunConfig { Workflow = WorkflowSelector.Registered("on") });
        Assert.Contains("'on', which is not registered", ToolResult(lead.Calls.Last()));

        Assert.Throws<ArgumentException>(() => WorkflowSelector.Declared<NamedHarness>("Report"));
    }

    /// <summary>The steps are runs a function starts, or background work of the run: both keep what the caller's run was limited to.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public async Task AWorkflowsSteps_KeepTheCallersLimits(bool background)
    {
        var probe = new SettingsProbe();
        var lead = new LeadModel(background ? "Slow" : "triage");
        var agent = new AgentConfig { Name = "lead", SystemInstructions = "Lead." }.WithChatClient(lead);
        await using var runtime = await Builder(
                background ? agent.WithToolHarness<BackgroundHarness>() : agent.WithToolHarness<NamedHarness>())
            .AddAgent("worker", new AgentConfig { Name = "worker", SystemInstructions = "Work." }.WithChatClient(ContentClient.Text("worked")))
            .WithMiddleware(probe)
            .AddWorkflow("one", AgentWorkflow.Create("one").AddAgent("work", "worker").Start("work"))
            .BuildAsync();
        var caller = (await runtime.CreateSessionAsync()).Key;
        var finished = new TaskCompletionSource<WorkflowCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = runtime.Subscribe<WorkflowCompletedEvent>(
            caller, AgentEventHierarchy.ThreadAndDescendants, evt => finished.TrySetResult(evt));

        await runtime.RunAsync("Work.", caller.SessionId, runConfig: new AgentRunConfig
        {
            Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove, Sandbox = new() { Escape = AgentSandboxEscapePolicy.Deny } }
        }).WaitAsync(Wait);
        Assert.True((await finished.Task.WaitAsync(Wait)).Success);

        Assert.True(probe.Seen.Count >= 2);
        Assert.All(probe.Seen, seen => Assert.Equal(AgentSandboxEscapePolicy.Deny, seen.RunConfig.Security?.Sandbox.Escape));
        // The caller approves its own calls; its steps still ask.
        Assert.Single(probe.Seen, seen => seen.RunConfig.Security?.Approval == AgentApprovalPolicy.AutoApprove);
    }

    [Fact]
    public async Task ABackgroundWorkflow_ReturnsAtOnce_AndStillBorrowsAndPublishes()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lead = new LeadModel("Slow");
        await using var runtime = await Builder(
                new AgentConfig { Name = "lead", SystemInstructions = "Lead." }
                    .WithChatClient(lead)
                    .WithToolHarness<BackgroundHarness>())
            .AddAgent("worker", new AgentConfig { Name = "worker", SystemInstructions = "Work." })
            .AddWorkflowHandler(new WaitForGate(gate.Task))
            .AddWorkflow("one", AgentWorkflow.Create("one")
                .AddHandlerNode("wait", "wait", "wait-for-gate")
                .AddAgent("work", "worker")
                .Start("wait")
                .From("wait").To("work").Done())
            .BuildAsync();
        var caller = (await runtime.CreateSessionAsync()).Key;
        var sessionId = caller.SessionId;
        var finished = new TaskCompletionSource<WorkflowCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = runtime.Subscribe<WorkflowCompletedEvent>(
            caller, AgentEventHierarchy.ThreadAndDescendants, evt => finished.TrySetResult(evt));

        var turn = await Ask(runtime, sessionId, Array.Empty<WorkflowRunConfig>());

        // The call returned while the workflow was still waiting.
        Assert.Equal("done", turn.Text);
        Assert.Contains("operation", Assert.Single(lead.Results), StringComparison.OrdinalIgnoreCase);
        Assert.False(finished.Task.IsCompleted);
        gate.TrySetResult();

        var completed = await finished.Task.WaitAsync(Wait);
        Assert.True(completed.Success, completed.ErrorMessage);
        // The caller's turn is over; the worker, which has no model, still borrowed the caller's.
        Assert.Equal("borrowed answer", completed.Output);
    }

    [Fact]
    public async Task TwoRunsQueuedOnOneNodeThread_EachNestTheirToolWorkflowBeneathTheirOwnRoot()
    {
        var worker = new CallsOnceClient("Inner");
        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowToolTests).Assembly.GetName().Name!)
            .WithPermissions()
            .AddAgent("worker", new AgentConfig { Name = "worker" }
                .WithChatClient(worker)
                .WithToolHarness<InnerHarness>(), isDefault: true)
            .AddAgent("helper", new AgentConfig { Name = "helper" }.WithChatClient(ContentClient.Text("helped")))
            .AddWorkflow("inner", AgentWorkflow.Create("inner").AddAgent("help", "helper").Start("help"))
            // Every run of "outer" uses the same node thread, so a second run's turn waits for the first.
            .AddWorkflow("outer", AgentWorkflow.Create("outer")
                .AddAgent("work", "worker", node => node.UseOwnThread(ThreadRetention.Reuse))
                .Start("work"))
            .BuildAsync();
        var sessionId = (await runtime.CreateSessionAsync()).SessionId;

        WorkflowRunConfig[] approve =
            [new WorkflowRunConfig { Target = WorkflowTarget.Node("work"), Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove } }];

        var first = runtime.RunWorkflowAsync("outer", "one", sessionId, approve);
        var second = runtime.RunWorkflowAsync("outer", "two", sessionId, approve);
        var roots = new[] { (await first.Started.WaitAsync(Wait)).RootThreadId, (await second.Started.WaitAsync(Wait)).RootThreadId };
        // The first turn holds the node thread while the second run's turn is queued behind it.
        await worker.FirstCall.WaitAsync(Wait);
        await Task.Delay(100);
        worker.Release();
        var results = await Task.WhenAll(first.Completion, second.Completion).WaitAsync(Wait);

        Assert.All(results, result => Assert.True(result.Success, result.Error));
        var innerRoots = new List<ThreadDescriptor>();
        await foreach (var thread in runtime.SessionStore.ListThreadsAsync(sessionId, new ThreadListRequest()))
        {
            if (thread.Key.ThreadId.StartsWith("wfrun.inner.", StringComparison.Ordinal))
                innerRoots.Add(thread);
        }
        Assert.Equal(2, innerRoots.Count);
        Assert.Equal(roots.Order(), innerRoots.Select(thread => thread.Parent?.ThreadId).Order());
    }
}

public sealed class InnerHarness
{
    [Workflow("Asks the helper.")]
    public static WorkflowRef Inner() => WorkflowRef.FromId("inner");
}

/// <summary>
/// Calls the tool once per turn, then answers. Its first call waits for <see cref="Release"/>.
/// </summary>
public sealed class CallsOnceClient(string tool) : IChatClient
{
    private readonly TaskCompletionSource _firstCall = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _calls;

    public Task FirstCall => _firstCall.Task;

    public void Release() => _release.TrySetResult();

    public void Dispose() { }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("once", null, "model") : null;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var number = Interlocked.Increment(ref _calls);
        if (number == 1)
        {
            _firstCall.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
        }
        var answered = messages.Last().Contents.OfType<FunctionResultContent>().Any();
        yield return new ChatResponseUpdate(
            ChatRole.Assistant,
            answered
                ? [new TextContent("worked")]
                : [new FunctionCallContent($"call-{number}", tool, new Dictionary<string, object?> { ["input"] = "help" })])
            { MessageId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.Stop };
    }
}

public sealed class WaitForGate(Task gate) : HPD.Graph.Abstractions.Handlers.IGraphNodeHandler<HPD.Graph.Core.Context.GraphContext>
{
    public string HandlerName => "wait-for-gate";

    public async Task<HPD.Graph.Abstractions.Execution.NodeExecutionResult> ExecuteAsync(
        HPD.Graph.Core.Context.GraphContext context,
        HPD.Graph.Abstractions.Handlers.HandlerInputs inputs,
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        return HPD.Graph.Abstractions.Execution.NodeExecutionResult.Success.Single(
            new Dictionary<string, object> { ["waited"] = true },
            TimeSpan.Zero,
            new HPD.Graph.Abstractions.Execution.NodeExecutionMetadata());
    }
}
