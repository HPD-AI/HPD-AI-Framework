using HPD.Agent;
using HPD.Agent.Workflows;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>A workflow's run root and node threads are routed the same way live and on replay after a restart.</summary>
public sealed class WorkflowThreadRouteTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("hpd-workflow-routes-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Sessions => Path.Combine(_root, "sessions");

    private Task<AgentRuntime> Restart() => new AgentRuntimeBuilder()
        .WithEventApplicationIdentity(typeof(WorkflowThreadRouteTests).Assembly.GetName().Name!)
        .WithFileSessionStore(Sessions)
        .BuildAsync();

    private static ThreadSetObservation ObserveLive(AgentRuntime runtime, ThreadKey anchor) =>
        runtime.Observe(ThreadSetScope.Thread(anchor));

    /// <summary>Reads live events until <paramref name="last"/> holds, or, with no condition, until none arrive for a while.</summary>
    private static async Task<List<AgentEventDelivery>> DrainUntilAsync(
        ThreadSetObservation observation, Func<AgentEvent, bool>? last)
    {
        var seen = new List<AgentEventDelivery>();
        using var stop = new CancellationTokenSource(Wait);
        await using var deliveries = observation.ReadAsync(ThreadSetReadStart.Live, stop.Token).GetAsyncEnumerator(stop.Token);
        while (true)
        {
            var next = deliveries.MoveNextAsync().AsTask();
            if (last is null && await Task.WhenAny(next, Task.Delay(500, stop.Token)) != next)
            {
                await stop.CancelAsync();
                try { await next; } catch (OperationCanceledException) { }
                return seen;
            }
            if (!await next)
                return seen;
            seen.Add(deliveries.Current.Delivery);
            if (last?.Invoke(deliveries.Current.Delivery.Event) == true)
                return seen;
        }
    }

    private static async Task<List<AgentEventDelivery>> ReplayAsync(ISessionStore store, ThreadKey thread)
    {
        var replayed = new List<AgentEventDelivery>();
        await foreach (var batch in store.ReadThreadDeliveriesAsync(
                           thread, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            replayed.AddRange(batch.Deliveries);
        return replayed;
    }

    /// <summary>The one path each thread's events were delivered on.</summary>
    private static Dictionary<ThreadKey, IReadOnlyList<ThreadKey>> PathsByThread(IEnumerable<AgentEventDelivery> seen)
    {
        var paths = new Dictionary<ThreadKey, IReadOnlyList<ThreadKey>>();
        foreach (var delivery in seen)
        {
            if (paths.TryGetValue(delivery.Route.Origin, out var known))
                Assert.Equal(known, delivery.Route.Path);
            else
                paths[delivery.Route.Origin] = delivery.Route.Path;
        }
        return paths;
    }

    private static async Task AssertReplayMatchesAsync(
        ISessionStore store, IReadOnlyDictionary<ThreadKey, IReadOnlyList<ThreadKey>> live)
    {
        foreach (var (thread, path) in live)
        {
            var replayed = await ReplayAsync(store, thread);
            Assert.NotEmpty(replayed);
            Assert.All(replayed, delivery => Assert.Equal(path, delivery.Route.Path));
        }
    }

    [Fact]
    public async Task AToolRunsRootAndNodeThreads_HaveTheSameRouteLiveAndOnReplay_IncludingAReusedThread()
    {
        // The lead calls the tool on its first model call of each turn, then answers.
        var lead = new ContentClient(call => call % 2 == 0
            ? [new FunctionCallContent($"call-{call}", "Report",
                new Dictionary<string, object?> { ["input"] = "the outage" })]
            : [new TextContent("done")]);
        var live = new List<AgentEventDelivery>();
        string sessionId;
        ThreadKey main;
        await using (var runtime = await new AgentRuntimeBuilder()
                         .WithEventApplicationIdentity(typeof(WorkflowThreadRouteTests).Assembly.GetName().Name!)
                         .WithFileSessionStore(Sessions)
                         .WithPermissions()
                         .AddAgent("lead", new AgentConfig { Name = "lead", SystemInstructions = "Lead." }
                             .WithChatClient(lead)
                             .WithToolHarness<ReportHarness>(), isDefault: true)
                         .AddAgent("researcher", new AgentConfig { Name = "researcher" }
                             .WithChatClient(ContentClient.Text("three facts")))
                         .AddAgent("writer", new AgentConfig { Name = "writer" }
                             .WithChatClient(ContentClient.Text("the report")))
                         .BuildAsync())
        {
            main = (await runtime.CreateSessionAsync()).Key;
            sessionId = main.SessionId;
            for (var turn = 0; turn < 2; turn++)
            {
                await using var observation = ObserveLive(runtime, main);
                await runtime.RunAsync(
                    "Write the report.",
                    sessionId,
                    runConfig: new AgentRunConfig
                    {
                        Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.AutoApprove }
                    }).WaitAsync(Wait);
                live.AddRange(await DrainUntilAsync(observation, evt => evt is WorkflowCompletedEvent));
            }
        }

        var paths = PathsByThread(live);
        var roots = paths.Keys.Where(key => key.ThreadId.StartsWith("wfrun.", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, roots.Count);
        // Each run root is beneath the thread that ran the tool.
        Assert.All(roots, root => Assert.Equal([main, root], paths[root]));
        // A thread of one run is beneath that run's root.
        var research = paths.Keys.Where(key => key.ThreadId.Contains(".research.", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, research.Count);
        Assert.All(research, thread =>
        {
            var runId = thread.ThreadId[(thread.ThreadId.LastIndexOf('.') + 1)..];
            Assert.Equal([main, roots.Single(root => root.ThreadId.EndsWith("." + runId, StringComparison.Ordinal)), thread],
                paths[thread]);
        });
        // The reused thread stays beneath the root of the run that created it, in both runs.
        var write = Assert.Single(paths.Keys, key => key.ThreadId.EndsWith(".write", StringComparison.Ordinal));
        var firstRoot = live.First(delivery => roots.Contains(delivery.Route.Origin)).Route.Origin;
        Assert.Equal(2, live.Count(delivery =>
            delivery.Route.Origin == write && delivery.Event is MessageTurnStartedEvent));
        Assert.Equal([main, firstRoot, write], paths[write]);

        await using var restarted = await Restart();
        await AssertReplayMatchesAsync(restarted.SessionStore, paths);
    }

    // A run stopped in the step between the agents runs the step again on resume, then the publisher.
    private Task<AgentRuntime> StartPost(IChatClient writer, IChatClient publisher, PausingStep step) => new AgentRuntimeBuilder()
        .WithEventApplicationIdentity(typeof(WorkflowThreadRouteTests).Assembly.GetName().Name!)
        .WithFileSessionStore(Sessions)
        .WithWorkflowStore(new HPD.Graph.Core.Storage.JsonGraphDefinitionStore(Path.Combine(_root, "workflows")))
        .AddAgent("writer", new AgentConfig { Name = "writer" }.WithChatClient(writer), isDefault: true)
        .AddAgent("publisher", new AgentConfig { Name = "publisher" }.WithChatClient(publisher))
        .AddWorkflowHandler(step)
        .AddWorkflow("post", AgentWorkflow.Create("post")
            .AddAgent("write", "writer", node => node.UseOwnThread(ThreadRetention.Reuse))
            .AddHandlerNode("pause", "pause", PausingStep.Name)
            .AddAgent("publish", "publisher")
            .Start("write")
            .From("write").To("pause").Done()
            .From("pause").To("publish").Done())
        .BuildAsync();

    [Fact]
    public async Task AResumedRunsThreads_HaveTheRouteTheyWereCreatedWith()
    {
        var writer = new EchoClient(_ => "the draft");
        var holding = new PausingStep(hold: true);
        WorkflowRunStart start;
        var live = new List<AgentEventDelivery>();
        await using (var first = await StartPost(writer, new EchoClient(_ => "early"), holding))
        {
            var run = first.RunWorkflowAsync("post", "Write.");
            start = await run.Started;
            await using var observation = ObserveLive(first, new ThreadKey(start.SessionId, start.RootThreadId));
            await holding.Reached.Task.WaitAsync(Wait);
            live.AddRange(await DrainUntilAsync(observation, last: null));
        }

        var root = new ThreadKey(start.SessionId, start.RootThreadId);
        // A new process learns the stored parents of the threads the resumed run uses.
        List<AgentEventDelivery> resumed;
        await using (var second = await StartPost(writer, new EchoClient(_ => "published"), new PausingStep(hold: false)))
        {
            await using var observation = ObserveLive(second, root);
            var result = await second.WorkflowRuns.ResumeAsync(start.RunId).Completion.WaitAsync(Wait);
            Assert.True(result.Success, result.Error);
            resumed = await DrainUntilAsync(observation, evt => evt is WorkflowCompletedEvent);
            live.AddRange(resumed);
        }

        var paths = PathsByThread(live);
        var write = new ThreadKey(start.SessionId, "wf.post.write");
        var publish = new ThreadKey(start.SessionId, $"wf.post.publish.{start.RunId}");
        Assert.Equal([root], paths[root]);
        Assert.Equal([root, write], paths[write]);
        Assert.Equal([root, publish], paths[publish]);
        // The resumed turn of the node is seen beneath the root.
        Assert.Contains(resumed, delivery => delivery.Route.Origin == publish && delivery.Event is MessageTurnStartedEvent);

        await using var restarted = await Restart();
        await AssertReplayMatchesAsync(restarted.SessionStore, paths);
    }
}
