using HPD.Agent;
using HPD.Agent.Workflows;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

/// <summary>One observation of a session sees a workflow run's root and node threads, live and on replay after a restart.</summary>
public sealed class WorkflowSessionObservationTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("hpd-workflow-observation-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Sessions => Path.Combine(_root, "sessions");

    /// <summary>Reads an observation until a condition holds, checking it again while nothing arrives.</summary>
    private static async Task<List<ThreadSetDelivery>> ReadUntilAsync(
        ThreadSetObservation observation,
        Func<IReadOnlyList<ThreadSetDelivery>, Task<bool>> done,
        Func<Task>? whileReading = null)
    {
        var seen = new List<ThreadSetDelivery>();
        using var stop = new CancellationTokenSource();
        await using var deliveries = observation.ReadAsync(cancellationToken: stop.Token).GetAsyncEnumerator(stop.Token);
        var acting = whileReading?.Invoke() ?? Task.CompletedTask;
        using var timeout = new CancellationTokenSource(Wait);
        Task<bool>? next = null;
        try
        {
            while (!acting.IsCompleted || !await done(seen))
            {
                next ??= deliveries.MoveNextAsync().AsTask();
                if (await Task.WhenAny(next, Task.Delay(50, timeout.Token)) != next)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    continue;
                }
                Assert.True(await next);
                next = null;
                seen.Add(deliveries.Current);
            }
            await acting;
            return seen;
        }
        finally
        {
            await stop.CancelAsync();
            if (next is not null)
            {
                try
                {
                    await next;
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    private static async Task<bool> AtHeadsAsync(ISessionStore store, string sessionId, IReadOnlyList<ThreadSetDelivery> seen)
    {
        if (seen.Count == 0)
            return false;
        await foreach (var thread in store.ListThreadsAsync(sessionId, new ThreadListRequest()))
        {
            if ((await store.GetThreadEventHeadAsync(thread.Key))!.ThreadSequenceNumber != seen[^1].Cursor[thread.Key].SequenceNumber)
                return false;
        }
        return true;
    }

    /// <summary>
    /// The one path each thread's events came with; every committed event of every thread read once, in order, except
    /// a stored delta whose message was already read live in chunks.
    /// </summary>
    private static async Task<Dictionary<ThreadKey, IReadOnlyList<ThreadKey>>> AssertReadOnceAsync(
        ISessionStore store, string sessionId, IReadOnlyList<ThreadSetDelivery> seen)
    {
        var paths = new Dictionary<ThreadKey, IReadOnlyList<ThreadKey>>();
        foreach (var item in seen)
        {
            if (paths.TryGetValue(item.Delivery.Route.Origin, out var known))
                Assert.Equal(known, item.Delivery.Route.Path);
            else
                paths[item.Delivery.Route.Origin] = item.Delivery.Route.Path;
        }
        await foreach (var thread in store.ListThreadsAsync(sessionId, new ThreadListRequest()))
        {
            var streamed = seen
                .Where(item => item.Delivery.Route.Origin == thread.Key && item.Delivery.Event.ThreadSequenceNumber == 0)
                .Select(item => DeltaMessageId(item.Delivery.Event))
                .OfType<string>()
                .ToHashSet();
            var expected = new List<long>();
            await foreach (var batch in store.ReadThreadEventsAsync(thread.Key, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            {
                expected.AddRange(batch.Events
                    .Where(evt => DeltaMessageId(evt) is not { } messageId || !streamed.Contains(messageId))
                    .Select(evt => evt.ThreadSequenceNumber));
            }
            Assert.Equal(
                expected,
                seen.Where(item => item.Delivery.Route.Origin == thread.Key && item.Delivery.Event.ThreadSequenceNumber > 0)
                    .Select(item => item.Delivery.Event.ThreadSequenceNumber));
        }
        return paths;
    }

    private static string? DeltaMessageId(AgentEvent evt) => evt switch
    {
        TextDeltaEvent text => text.MessageId,
        ReasoningDeltaEvent reasoning => reasoning.MessageId,
        _ => null
    };

    [Fact]
    public async Task ASessionObservation_SeesAWorkflowRunsRootAndNodeThreads_LiveAndOnReplayAfterARestart()
    {
        // The lead calls the workflow tool on its first model call, then answers.
        var lead = new ContentClient(call => call % 2 == 0
            ? [new FunctionCallContent($"call-{call}", "Report",
                new Dictionary<string, object?> { ["input"] = "the outage" })]
            : [new TextContent("done")]);
        string sessionId;
        ThreadKey main;
        Dictionary<ThreadKey, IReadOnlyList<ThreadKey>> livePaths;
        await using (var runtime = await new AgentRuntimeBuilder()
                         .WithEventApplicationIdentity(typeof(WorkflowSessionObservationTests).Assembly.GetName().Name!)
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
            sessionId = await runtime.CreateSessionAsync();
            main = new ThreadKey(sessionId, "main");
            var workflowDone = false;
            await using var observation = runtime.Observe(ThreadSetScope.Session(sessionId));
            var live = await ReadUntilAsync(
                observation,
                async seen => workflowDone && await AtHeadsAsync(runtime.SessionStore, sessionId, seen),
                async () =>
                {
                    await runtime.RunAsync(
                        "Write the report.",
                        sessionId,
                        runConfig: new AgentRunConfig
                        {
                            Security = new AgentSecurityRunConfig { Approval = AgentApprovalPolicy.AutoApprove }
                        }).WaitAsync(Wait);
                    workflowDone = true;
                });

            Assert.Contains(live, item => item.Delivery.Event is WorkflowCompletedEvent);
            Assert.Contains(live, item => item.IsLive && item.Delivery.Route.Origin.ThreadId.StartsWith("wfrun.", StringComparison.Ordinal));
            livePaths = await AssertReadOnceAsync(runtime.SessionStore, sessionId, live);
        }

        var root = Assert.Single(livePaths.Keys, key => key.ThreadId.StartsWith("wfrun.", StringComparison.Ordinal));
        Assert.Equal([main, root], livePaths[root]);
        var nodes = livePaths.Keys.Where(key => key.ThreadId.StartsWith("wf.", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, nodes.Count);
        Assert.All(nodes, node => Assert.Equal([main, root, node], livePaths[node]));

        await using var restarted = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowSessionObservationTests).Assembly.GetName().Name!)
            .WithFileSessionStore(Sessions)
            .BuildAsync();
        await using var replay = restarted.Observe(ThreadSetScope.Session(sessionId));
        var replayed = await ReadUntilAsync(replay, seen => AtHeadsAsync(restarted.SessionStore, sessionId, seen));

        Assert.All(replayed, item => Assert.False(item.IsLive));
        var replayedPaths = await AssertReadOnceAsync(restarted.SessionStore, sessionId, replayed);
        Assert.Equal(livePaths.Keys.ToHashSet(), replayedPaths.Keys.ToHashSet());
        Assert.All(livePaths, pair => Assert.Equal(pair.Value, replayedPaths[pair.Key]));
    }
}
