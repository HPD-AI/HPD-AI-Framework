using System.Collections.Concurrent;
using FluentAssertions;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Channels;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Journal;
using HPD.Graph.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Graph.Tests.Journal;

/// <summary>
/// Ready-set scheduling and the execution journal (proposal 009): nodes start when their inputs settle, every node
/// commits when it settles, and an execution resumes from its journal. A crash is simulated by a store that stops
/// accepting entries; the execution is then resumed from what the store holds.
/// </summary>
public sealed class JournalExecutionTests
{
    private const string Run = "run";

    private readonly ConcurrentDictionary<string, int> _runs = new();
    private readonly InMemoryGraphJournalStore _store = new();

    /// <summary>A handler whose result is given per call; it counts its runs.</summary>
    private sealed class Step(string name, ConcurrentDictionary<string, int> runs, Func<int, GraphContext, Task<NodeExecutionResult>> body)
        : IGraphNodeHandler<GraphContext>
    {
        private int _calls;

        public string HandlerName => name;

        public async Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            runs.AddOrUpdate(Key(context), 1, (_, count) => count + 1);
            return await body(Interlocked.Increment(ref _calls), context);
        }

        // Inside a map item the count is kept per item.
        private string Key(GraphContext context) =>
            context.Channels.Contains("input:index") ? $"{name}[{context.Channels["input:index"].Get<object>()}]" : name;
    }

    private static NodeExecutionResult Done(object? value = null) => NodeExecutionResult.Success.Single(
        new Dictionary<string, object> { ["output"] = value ?? "done" }, TimeSpan.Zero, new NodeExecutionMetadata());

    private static Func<int, GraphContext, Task<NodeExecutionResult>> Returns(object? value = null) =>
        (_, _) => Task.FromResult(Done(value));

    /// <summary>Accepts entries until <paramref name="crashAt"/> matches one, then refuses all: the process died.</summary>
    private sealed class CrashingStore(IGraphJournalStore inner, Func<GraphJournalEntry, bool> crashAt) : IGraphJournalStore
    {
        private volatile bool _crashed;

        public GraphJournalPersistence PersistenceCapability => inner.PersistenceCapability;

        public Task AppendAsync(string executionId, long expectedSequence, IReadOnlyList<GraphJournalEntry> entries, CancellationToken ct = default)
        {
            if (_crashed || entries.Any(crashAt))
            {
                _crashed = true;
                throw new IOException("crashed");
            }

            return inner.AppendAsync(executionId, expectedSequence, entries, ct);
        }

        public Task<IReadOnlyList<GraphJournalEntry>> ReadAsync(string executionId, long fromSequence = 0, CancellationToken ct = default) =>
            inner.ReadAsync(executionId, fromSequence, ct);

        public Task<GraphJournalClaim?> ClaimAsync(string executionId, string owner, TimeSpan lease, CancellationToken ct = default) =>
            inner.ClaimAsync(executionId, owner, lease, ct);

        public Task<GraphJournalClaim?> RenewAsync(GraphJournalClaim claim, TimeSpan lease, CancellationToken ct = default) =>
            inner.RenewAsync(claim, lease, ct);

        public Task ReleaseAsync(GraphJournalClaim claim, CancellationToken ct = default) => inner.ReleaseAsync(claim, ct);

        public Task<IReadOnlyList<GraphJournalExecution>> ListUnfinishedAsync(string? ownerKey = null, CancellationToken ct = default) =>
            inner.ListUnfinishedAsync(ownerKey, ct);

        public Task DeleteAsync(string executionId, CancellationToken ct = default) => inner.DeleteAsync(executionId, ct);

        public Task DeleteOwnedAsync(string ownerKey, CancellationToken ct = default) => inner.DeleteOwnedAsync(ownerKey, ct);
    }

    private IServiceProvider Services(params (string Name, Func<int, GraphContext, Task<NodeExecutionResult>> Body)[] steps) =>
        Services(null, steps);

    private IServiceProvider Services(INodeApprover? approver, params (string Name, Func<int, GraphContext, Task<NodeExecutionResult>> Body)[] steps)
    {
        var services = new ServiceCollection();
        foreach (var (name, body) in steps)
            services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step(name, _runs, body));
        if (approver is not null)
            services.AddSingleton(approver);
        return services.BuildServiceProvider();
    }

    private static GraphContext Context(GraphDefinition graph, IServiceProvider services, GraphChannelSet? channels = null) =>
        new(Run, graph, services, channels);

    private Task<GraphContext> ExecuteAsync(GraphDefinition graph, IServiceProvider services, IGraphJournalStore? store = null, GraphChannelSet? channels = null) =>
        new GraphOrchestrator<GraphContext>(services, journalStore: store ?? _store).ExecuteAsync(Context(graph, services, channels));

    private Task<GraphContext> ResumeAsync(GraphDefinition graph, IServiceProvider services) =>
        new GraphOrchestrator<GraphContext>(services, journalStore: _store).ResumeAsync(Context(graph, services));

    private Task CrashAsync(GraphDefinition graph, IServiceProvider services, Func<GraphJournalEntry, bool> crashAt) =>
        Assert.ThrowsAsync<GraphJournalAppendException>(() => ExecuteAsync(graph, services, new CrashingStore(_store, crashAt)));

    private async Task<IReadOnlyList<GraphJournalEntry>> JournalAsync() => await _store.ReadAsync(Run);

    private static bool Settled(GraphJournalEntry entry, string path) => entry is NodeSettledEntry settled && settled.NodePath == path;

    private async Task UntilSettledAsync(params string[] paths)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!paths.All(path => _store.ReadAsync(Run).Result.Any(entry => Settled(entry, path))))
            await Task.Delay(5, timeout.Token);
    }

    private static GraphDefinition Fan(Action<NodeBuilder>? configureLast = null) => new GraphBuilder().WithName("fan")
        .AddHandlerNode("a", "a", "a")
        .AddHandlerNode("b", "b", "b")
        .AddHandlerNode("c", "c", "c", configureLast)
        .AddHandlerNode("join", "join", "join")
        .Start("a", "b", "c")
        .From("a", "b", "c").To("join").Done()
        .Build();

    [Fact]
    public async Task ANodeStartsAsSoonAsItsInputsSettle_WithoutWaitingForUnrelatedNodes()
    {
        var afterRan = new TaskCompletionSource();
        var graph = new GraphBuilder().WithName("ready")
            .AddHandlerNode("slow", "slow", "slow")
            .AddHandlerNode("fast", "fast", "fast")
            .AddHandlerNode("after", "after", "after")
            .Start("slow", "fast")
            .From("fast").To("after").Done()
            .Build();
        var services = Services(
            ("slow", async (_, _) =>
            {
                // A layer would hold "after" back until this settles; the ready set does not.
                await afterRan.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return Done();
            }),
            ("fast", Returns()),
            ("after", (_, _) =>
            {
                afterRan.SetResult();
                return Task.FromResult(Done());
            }));

        var context = await ExecuteAsync(graph, services);

        context.CompletedNodes.Should().Contain(["slow", "fast", "after"]);
        var journal = await JournalAsync();
        var afterStarted = journal.OfType<NodeStartedEntry>().Single(entry => entry.NodePath == "after").Sequence;
        var slowSettled = journal.OfType<NodeSettledEntry>().Single(entry => entry.NodePath == "slow").Sequence;
        afterStarted.Should().BeLessThan(slowSettled);
    }

    [Fact]
    public async Task ACrashedExecutionResumes_WithoutRunningSettledNodesAgain_AndRunsAnInFlightIdempotentNodeAgain()
    {
        var services = Services(("a", Returns()), ("b", Returns()), ("join", Returns()),
            ("c", async (call, _) =>
            {
                if (call == 1)
                    await UntilSettledAsync("a", "b");
                return Done();
            }));

        var graph = Fan();
        await CrashAsync(graph, services, entry => Settled(entry, "c"));
        var context = await ResumeAsync(graph, services);

        _runs.Should().Contain(new KeyValuePair<string, int>("a", 1));
        _runs.Should().Contain(new KeyValuePair<string, int>("b", 1));
        _runs.Should().Contain(new KeyValuePair<string, int>("c", 2));
        _runs.Should().Contain(new KeyValuePair<string, int>("join", 1));
        context.CompletedNodes.Should().Contain(["a", "b", "c", "join"]);
        (await JournalAsync()).Last().Should().BeOfType<ExecutionEndedEntry>()
            .Which.Status.Should().Be(GraphExecutionStatus.Succeeded);
    }

    [Fact]
    public async Task ASubGraphNamedByReference_ResumesFromTheRegistry_AndIsCheckedAgainWhenTheResumeStarts()
    {
        var services = Services(("first", Returns()), ("one", Returns()), ("two", Returns()));
        var registry = new HPD.Graph.Core.Registry.InMemoryGraphRegistry();
        registry.RegisterGraph("inner", new GraphBuilder().WithName("inner")
            .AddHandlerNode("one", "one", "one")
            .AddHandlerNode("two", "two", "two")
            .Start("one")
            .From("one").To("two").Done()
            .Build());
        var graph = new GraphBuilder().WithName("outer")
            .AddHandlerNode("first", "first", "first")
            .AddNode("sub", "sub", NodeType.SubGraph, null, node => node.WithSubGraphRef("inner"))
            .Start("first")
            .From("first").To("sub").Done()
            .Build();
        await Assert.ThrowsAsync<GraphJournalAppendException>(() =>
            new GraphOrchestrator<GraphContext>(services, journalStore: new CrashingStore(_store, entry =>
                    entry is NodeSettledEntry settled && settled.NodePath.EndsWith("two", StringComparison.Ordinal)),
                    graphRegistry: registry)
                .ExecuteAsync(Context(graph, services)));

        var withoutRegistry = await Assert.ThrowsAsync<InvalidOperationException>(() => ResumeAsync(graph, services));
        withoutRegistry.Message.Should().Contain("no graph registry");
        _runs["two"].Should().Be(1, "the reference is checked before anything runs again");

        var context = await new GraphOrchestrator<GraphContext>(services, journalStore: _store, graphRegistry: registry)
            .ResumeAsync(Context(graph, services));

        _runs["first"].Should().Be(1);
        _runs["one"].Should().Be(1);
        _runs["two"].Should().Be(2);
        context.CompletedNodes.Should().Contain(["first", "sub"]);
    }

    [Fact]
    public async Task AResumeReportsTheStartOfTheSameExecution_AndOnlyTheNodesItRuns()
    {
        var services = Services(("a", Returns()), ("b", Returns()), ("c", Returns()), ("join", Returns()));
        var graph = Fan();
        await CrashAsync(graph, services, entry => Settled(entry, "c"));

        var coordinator = new HPD.Events.Core.EventCoordinator();
        await using var inbox = coordinator.CreateChannelInbox(HPD.Events.EventChannel.Synchronous);
        await new GraphOrchestrator<GraphContext>(services, journalStore: _store)
            .ResumeAsync(new GraphContext(Run, graph, services) { EventCoordinator = coordinator });
        var events = new List<HPD.Events.Event>();
        while (inbox.Reader.TryRead(out var evt))
            events.Add(evt);

        var started = (await JournalAsync()).OfType<ExecutionStartedEntry>().Single();
        events.OfType<HPD.Graph.Abstractions.Events.GraphExecutionStartedEvent>().Should().ContainSingle()
            .Which.JournalSequence.Should().Be(started.Sequence);
        events.OfType<HPD.Graph.Abstractions.Events.GraphExecutionCompletedEvent>().Should().ContainSingle();
        events.OfType<HPD.Graph.Abstractions.Events.NodeExecutionStartedEvent>().Select(evt => evt.NodeId)
            .Should().BeEquivalentTo(["c", "join"]);
    }

    [Fact]
    public async Task AnInFlightNodeThatMayNotRunTwice_SettlesFailedAsEffectUnknown_AndItsErrorPolicyApplies()
    {
        var graph = Fan(node => node
            .WithReplay(NodeReplayPolicy.Never)
            .WithErrorPolicy(ErrorPropagationPolicy.Isolate()));
        var services = Services(("a", Returns()), ("b", Returns()), ("join", Returns()),
            ("c", async (_, _) =>
            {
                await UntilSettledAsync("a", "b");
                return Done();
            }));

        await CrashAsync(graph, services, entry => Settled(entry, "c"));
        var context = await ResumeAsync(graph, services);

        _runs.Should().Contain(new KeyValuePair<string, int>("c", 1));
        var c = (await JournalAsync()).OfType<NodeSettledEntry>().Single(entry => entry.NodePath == "c");
        c.Outcome.Should().Be(GraphNodeOutcome.Failed);
        c.Error!.Code.Should().Be(GraphEffectUnknownException.Reason);
        context.InternalFailedNodes.Should().ContainKey("c");
        _runs.Should().Contain(new KeyValuePair<string, int>("join", 1), "an isolated failure lets the join run");
    }

    [Fact]
    public async Task AMapResumesOnlyItsUnfinishedItems()
    {
        var each = new GraphBuilder().WithName("each").AddHandlerNode("work", "work", "work").Start("work").Build();
        var graph = new GraphBuilder().WithName("map")
            .AddHandlerNode("prepare", "prepare", "prepare")
            .AddMapNode("map", each, maxParallel: 1)
            .Start("prepare")
            .From("prepare").To("map").Done()
            .Build();
        var services = Services(
            ("prepare", Returns(new List<object> { "w", "x", "y", "z" })),
            ("work", (_, context) => Task.FromResult(Done(context.Channels["input:item"].Get<object>()))));

        await CrashAsync(graph, services, entry => Settled(entry, "map/2/work"));
        var context = await ResumeAsync(graph, services);

        _runs.Should().Contain(new KeyValuePair<string, int>("prepare", 1));
        _runs.Should().Contain(new KeyValuePair<string, int>("work[0]", 1));
        _runs.Should().Contain(new KeyValuePair<string, int>("work[1]", 1));
        _runs.Should().Contain(new KeyValuePair<string, int>("work[2]", 2));
        _runs.Should().Contain(new KeyValuePair<string, int>("work[3]", 1));
        var results = (List<object?>)context.Channels["node_output:map:port:0"].Get<Dictionary<string, object>>()!["results"];
        results.Should().HaveCount(4);
    }

    private sealed class Approver(Func<int, NodeApprovalDecision> answer) : INodeApprover
    {
        public int Asked { get; private set; }

        public Task<NodeApprovalDecision> RequestAsync(NodeApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(++Asked));
    }

    private static GraphDefinition Approval() => new GraphBuilder().WithName("approval")
        .AddHandlerNode("draft", "draft", "draft", node => node.RequiresApproval())
        .AddHandlerNode("publish", "publish", "publish")
        .Start("draft")
        .From("draft").To("publish").Done()
        .Build();

    [Fact]
    public async Task AnApprovalAnsweredWhileTheExecutionWasStopped_IsNotAskedAgain_AndItsNodeDoesNotRunAgain()
    {
        var approver = new Approver(_ => new NodeApprovalDecision(true));
        var services = Services(approver, ("draft", Returns()), ("publish", Returns()));

        // The process dies while the approval waits.
        var graph = Approval();
        await CrashAsync(graph, services, entry => entry is SuspensionAnsweredEntry);
        var waiting = (await JournalAsync()).OfType<NodeSuspendedEntry>().Single();
        waiting.Reason.Should().Be(GraphSuspensionReasons.Approval);
        await _store.AnswerSuspensionAsync(Run, waiting.Token, new GraphSuspensionAnswer { Approved = true });
        var context = await ResumeAsync(graph, services);

        approver.Asked.Should().Be(1, "the recorded answer is used");
        _runs.Should().Contain(new KeyValuePair<string, int>("draft", 1));
        _runs.Should().Contain(new KeyValuePair<string, int>("publish", 1));
        context.CompletedNodes.Should().Contain("publish");
    }

    [Fact]
    public async Task AnApprovalNobodyAnswered_IsAskedAgain_WithoutRunningItsNodeAgain()
    {
        var approver = new Approver(_ => new NodeApprovalDecision(true));
        var services = Services(approver, ("draft", Returns()), ("publish", Returns()));

        var graph = Approval();
        await CrashAsync(graph, services, entry => entry is SuspensionAnsweredEntry);
        var context = await ResumeAsync(graph, services);

        approver.Asked.Should().Be(2);
        _runs.Should().Contain(new KeyValuePair<string, int>("draft", 1));
        context.CompletedNodes.Should().Contain("publish");
    }

    [Fact]
    public async Task AnAnsweredExternalSuspension_SettlesTheNodeWithTheAnswer()
    {
        var graph = new GraphBuilder().WithName("external")
            .AddHandlerNode("ask", "ask", "ask")
            .AddHandlerNode("use", "use", "use")
            .Start("ask")
            .From("ask").To("use").Done()
            .Build();
        var services = Services(
            ("ask", (_, _) => Task.FromResult<NodeExecutionResult>(
                NodeExecutionResult.Suspended.ForExternalTask("token-1", message: "waiting"))),
            ("use", Returns()));

        await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));
        await _store.AnswerSuspensionAsync(Run, "token-1", new GraphSuspensionAnswer
        {
            Outputs = new Dictionary<string, GraphJournalValue> { ["answer"] = GraphJournalValue.Of("yes") }
        });
        var context = await ResumeAsync(graph, services);

        _runs.Should().Contain(new KeyValuePair<string, int>("ask", 1));
        context.Channels["node_output:ask:port:0"].Get<Dictionary<string, object>>()!["answer"].Should().Be("yes");
        context.CompletedNodes.Should().Contain("use");
    }

    [Theory]
    [InlineData("write")]
    [InlineData("check")]
    public async Task ALoopResumesInThePassItWasOn_WithItsTraversalCounts(string crashIn)
    {
        var graph = new GraphBuilder().WithName("loop")
            .AddHandlerNode("write", "write", "write")
            .AddHandlerNode("check", "check", "check")
            .Start("write")
            .Output("write")
            .From("write").To("check").Done()
            .From("check").To("write").WhenContains("output", "again").Done()
            .Build();
        var services = Services(
            ("write", (_, context) => Task.FromResult(Done($"draft {context.CurrentIteration}"))),
            ("check", (_, context) => Task.FromResult(Done(
                context.CurrentIteration < 2 ? $"again {context.CurrentIteration}" : "good"))));

        // Crash as the node settles in the second pass.
        await CrashAsync(graph, services, entry => entry is NodeSettledEntry { Iteration: 1 } settled && settled.NodePath == crashIn);
        await ResumeAsync(graph, services);

        var journal = await JournalAsync();
        journal.OfType<NodeSettledEntry>().Select(entry => $"{entry.NodePath}@{entry.Iteration}")
            .Should().Equal("write@0", "check@0", "write@1", "check@1", "write@2", "check@2");
        journal.OfType<EdgeTraversedEntry>().Select(entry => (entry.Count, entry.Iteration))
            .Should().Equal((1, 0), (2, 1));
        _runs.Values.Sum().Should().Be(7, "only the node in flight at the crash runs twice");
    }

    [Fact]
    public async Task APollingNodeResumesItsPolling_FromTheJournaledState()
    {
        var graph = new GraphBuilder().WithName("poll").AddHandlerNode("poll", "poll", "poll").Start("poll").Build();
        var services = Services(("poll", (call, _) => Task.FromResult<NodeExecutionResult>(call >= 6
            ? Done()
            : NodeExecutionResult.Suspended.ForPolling("polling", TimeSpan.FromMilliseconds(5), TimeSpan.FromMinutes(1)))));

        await CrashAsync(graph, services, entry => entry is PollAttemptedEntry { PollAttempt: 2 });
        var before = (await JournalAsync()).OfType<PollAttemptedEntry>().ToList();
        await ResumeAsync(graph, services);

        var after = (await JournalAsync()).OfType<PollAttemptedEntry>().Skip(before.Count).ToList();
        after.Should().NotBeEmpty();
        after[0].PollAttempt.Should().Be(1, "polling carries on from the last journaled attempt");
        after.Should().OnlyContain(poll => poll.PollingStartedAt == before[0].PollingStartedAt);
    }

    [Fact]
    public async Task TwoProcessesCannotRunOneExecutionAtOnce()
    {
        var graph = new GraphBuilder().WithName("claimed").AddHandlerNode("a", "a", "a").Start("a").Build();
        var services = Services(("a", Returns()));
        await using var held = new Holder(await _store.ClaimAsync(Run, "another-process", TimeSpan.FromMinutes(1)), _store);

        await Assert.ThrowsAsync<GraphExecutionClaimedException>(() => ExecuteAsync(graph, services));
        _runs.Should().BeEmpty();
    }

    private sealed class Holder(GraphJournalClaim? claim, IGraphJournalStore store) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            if (claim is not null)
                await store.ReleaseAsync(claim);
        }
    }

    [Fact]
    public async Task AJournalAppendFailureFailsTheRun_AndNothingUnjournaledIsApplied()
    {
        var graph = new GraphBuilder().WithName("append").AddHandlerNode("a", "a", "a").Start("a").Build();
        var services = Services(("a", Returns()));
        var context = Context(graph, services);

        await Assert.ThrowsAsync<GraphJournalAppendException>(() =>
            new GraphOrchestrator<GraphContext>(services, journalStore: new CrashingStore(_store, entry => Settled(entry, "a")))
                .ExecuteAsync(context));

        _runs.Should().Contain(new KeyValuePair<string, int>("a", 1));
        context.CompletedNodes.Should().NotContain("a");
        context.Channels.Contains("node_output:a:port:0").Should().BeFalse();
    }

    [Fact]
    public async Task TheCommittedStateDoesNotDependOnSettleOrder()
    {
        async Task<(GraphContext Context, List<string> Order)> RunOnce(string id, int aDelay, int bDelay)
        {
            var graph = new GraphBuilder().WithName("order")
                .AddHandlerNode("a", "a", "a")
                .AddHandlerNode("b", "b", "b")
                .Start("a", "b")
                .Build();
            var services = Services(
                ("a", async (_, context) =>
                {
                    await Task.Delay(aDelay);
                    context.Channels["log"].Update(["a"]);
                    context.Channels["a-value"].Set(1);
                    return Done("a");
                }),
                ("b", async (_, context) =>
                {
                    await Task.Delay(bDelay);
                    context.Channels["log"].Update(["b"]);
                    context.Channels["b-value"].Set(2);
                    return Done("b");
                }));
            var store = new InMemoryGraphJournalStore();
            var channels = new GraphChannelSet();
            channels.Add(new AppendChannel<string>("log"));
            var context = await new GraphOrchestrator<GraphContext>(services, journalStore: store)
                .ExecuteAsync(new GraphContext(id, graph, services, channels));
            var order = (await store.ReadAsync(id)).OfType<NodeSettledEntry>().Select(entry => entry.NodePath).ToList();
            return (context, order);
        }

        var first = await RunOnce("first", 1, 200);
        var second = await RunOnce("second", 200, 1);

        first.Order.Should().Equal("a", "b");
        second.Order.Should().Equal("b", "a");
        foreach (var (context, _) in new[] { first, second })
        {
            context.CompletedNodes.Should().BeEquivalentTo("a", "b");
            context.Channels["log"].Get<List<string>>().Should().BeEquivalentTo("a", "b");
            context.Channels["a-value"].Get<int>().Should().Be(1);
            context.Channels["b-value"].Get<int>().Should().Be(2);
        }
    }

    [Fact]
    public async Task TwoNodesThatCanRunAtOnce_MayNotBothWriteALastValueChannel()
    {
        var graph = new GraphBuilder().WithName("conflict")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("b", "b", "b")
            .Start("a", "b")
            .Build();
        var services = Services(
            ("a", (_, context) =>
            {
                context.Channels["shared"].Set("a");
                return Task.FromResult(Done());
            }),
            ("b", (_, context) =>
            {
                context.Channels["shared"].Set("b");
                return Task.FromResult(Done());
            }));

        var error = await Assert.ThrowsAsync<GraphChannelConflictException>(() => ExecuteAsync(graph, services));

        error.Channel.Should().Be("shared");
        (await JournalAsync()).Last().Should().BeOfType<ExecutionEndedEntry>()
            .Which.Status.Should().Be(GraphExecutionStatus.Failed);
    }

    [Fact]
    public async Task NodesInSequenceMayWriteTheSameLastValueChannel()
    {
        var graph = new GraphBuilder().WithName("sequence")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("b", "b", "b")
            .Start("a")
            .From("a").To("b").Done()
            .Build();
        var services = Services(
            ("a", (_, context) =>
            {
                context.Channels["shared"].Set("a");
                return Task.FromResult(Done());
            }),
            ("b", (_, context) =>
            {
                context.Channels["shared"].Set("b");
                return Task.FromResult(Done());
            }));

        var context = await ExecuteAsync(graph, services);

        context.Channels["shared"].Get<string>().Should().Be("b");
    }

    [Fact]
    public async Task AResumedExecutionIsRefused_WhenTheGraphOrANodeVersionChanged_OrItEnded()
    {
        var graph = new GraphBuilder().WithName("revision").AddHandlerNode("a", "a", "a").Start("a").Build();
        var services = Services(("a", Returns()));
        await CrashAsync(graph, services, entry => Settled(entry, "a"));

        var changed = new GraphBuilder().WithName("revision").AddHandlerNode("a", "a", "a").AddHandlerNode("b", "b", "a")
            .Start("a").From("a").To("b").Done().Build();
        (await Assert.ThrowsAsync<GraphResumeException>(() => ResumeAsync(changed, services)))
            .Code.Should().Be(GraphResumeException.GraphChanged);

        var versioned = graph with { Nodes = graph.Nodes.Select(node => node.Id == "a" ? node with { Version = "2.0" } : node).ToList() };
        (await Assert.ThrowsAsync<GraphResumeException>(() => ResumeAsync(versioned, services)))
            .Code.Should().Be(GraphResumeException.NodeVersionChanged);

        await ResumeAsync(graph, services);
        (await Assert.ThrowsAsync<GraphResumeException>(() => ResumeAsync(graph, services)))
            .Code.Should().Be(GraphResumeException.Ended);
    }

    [Fact]
    public async Task AnExecutionCreatedToRunLater_IsListedWithItsOwner_AndRunsWhenResumed()
    {
        var graph = new GraphBuilder().WithName("later").AddHandlerNode("a", "a", "a").Start("a").Build();
        var services = Services(("a", (_, context) => Task.FromResult(Done(context.Channels["request"].Get<string>()))));
        var created = new GraphContext(Run, graph, services) { OwnerKey = "session" };
        created.Channels["request"].Set("go");
        IGraphJournalStore store = new Core.Storage.InMemoryGraphDefinitionStore();

        await new GraphOrchestrator<GraphContext>(services, journalStore: store).CreateAsync(created);
        var listed = (await store.ListUnfinishedAsync("session")).Should().ContainSingle().Which;
        var context = await new GraphOrchestrator<GraphContext>(services, journalStore: store)
            .ResumeAsync(Context(graph, services));

        listed.ExecutionId.Should().Be(Run);
        _runs.Should().Contain(new KeyValuePair<string, int>("a", 1));
        context.Channels["node_output:a:port:0"].Get<Dictionary<string, object>>()!["output"].Should().Be("go");
        (await store.ListUnfinishedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ASubGraphsNodesAreJournaledUnderItsPath_AndResumeWhereTheyGotTo()
    {
        var inner = new GraphBuilder().WithName("inner")
            .AddHandlerNode("first", "first", "first")
            .AddHandlerNode("second", "second", "second")
            .Start("first")
            .From("first").To("second").Done()
            .Build();
        var graph = new GraphBuilder().WithName("outer")
            .AddSubGraphNode("sub", "sub", inner)
            .Start("sub")
            .Build();
        var services = Services(("first", Returns()), ("second", Returns()));

        await CrashAsync(graph, services, entry => Settled(entry, "sub/second"));
        var context = await ResumeAsync(graph, services);

        _runs.Should().Contain(new KeyValuePair<string, int>("first", 1));
        _runs.Should().Contain(new KeyValuePair<string, int>("second", 2));
        context.CompletedNodes.Should().Contain("sub");
        (await JournalAsync()).OfType<NodeSettledEntry>().Select(entry => entry.NodePath)
            .Should().Equal("sub/first", "sub/second", "sub");
    }

    /// <summary>Records the date-time each call is given.</summary>
    private sealed class SeesNow : HPD.Graph.Abstractions.Expressions.IGraphFunction
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        public HPD.Graph.Abstractions.Expressions.OperatorDescriptor Descriptor { get; } = new(
            "seesNow", HPD.Graph.Abstractions.Expressions.OperatorCategory.Function, 1, 1,
            [HPD.Graph.Abstractions.Expressions.ExpressionTypes.DateTime], HPD.Graph.Abstractions.Expressions.ExpressionTypes.Boolean,
            Approximate: false, AcceptsMissing: false, Symbol: null, "Records now.", [], [], []);

        public System.Text.Json.JsonElement Invoke(HPD.Graph.Abstractions.Expressions.GraphFunctionContext context)
        {
            Seen.Enqueue(context.Arguments[0].GetString()!);
            return System.Text.Json.JsonDocument.Parse("true").RootElement.Clone();
        }
    }

    [Fact]
    public async Task NowIsTheJournaledStartTime_SoAResumedExecutionSeesTheSameValue()
    {
        var seen = new SeesNow();
        var collection = new ServiceCollection();
        foreach (var name in new[] { "a", "b" })
            collection.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step(name, _runs, Returns()));
        collection.AddSingleton<HPD.Graph.Abstractions.Expressions.IGraphFunction>(seen);
        var services = collection.BuildServiceProvider();
        var graph = new GraphBuilder().WithName("now")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("b", "b", "b")
            .Start("a")
            .From("a").To("b").When(HPD.Graph.Abstractions.Expressions.ExpressionJson.Parse("""{"seesNow": {"now": []}}"""))
            .Done()
            .Build();

        await CrashAsync(graph, services, entry => Settled(entry, "b"));
        await Task.Delay(20);
        var context = await ResumeAsync(graph, services);

        context.CompletedNodes.Should().Contain("b");
        var started = (await JournalAsync()).OfType<ExecutionStartedEntry>().Single().At;
        seen.Seen.Should().HaveCountGreaterThanOrEqualTo(2);
        seen.Seen.Distinct().Should().ContainSingle().Which.Should().Be(
            HPD.Graph.Core.Expressions.DateValues.Write(started));
    }

    /// <summary>A function whose result changes on every call, as a clock or random source would.</summary>
    private sealed class Counter(bool deterministic) : HPD.Graph.Abstractions.Expressions.IGraphFunction
    {
        private int _calls;

        public int Calls => _calls;

        public bool IsDeterministic => deterministic;

        public HPD.Graph.Abstractions.Expressions.OperatorDescriptor Descriptor { get; } = new(
            "counter", HPD.Graph.Abstractions.Expressions.OperatorCategory.Function, 0, 0, [],
            HPD.Graph.Abstractions.Expressions.ExpressionTypes.Number,
            Approximate: false, AcceptsMissing: false, Symbol: null, "Counts its calls.", [], [], []);

        public System.Text.Json.JsonElement Invoke(HPD.Graph.Abstractions.Expressions.GraphFunctionContext context) =>
            System.Text.Json.JsonDocument.Parse(Interlocked.Increment(ref _calls).ToString()).RootElement.Clone();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANonDeterministicFunctionsResultIsJournaled_AndAResumedRunReadsIt(bool deterministic)
    {
        var counter = new Counter(deterministic);
        var collection = new ServiceCollection();
        foreach (var name in new[] { "a", "b" })
            collection.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step(name, _runs, Returns()));
        collection.AddSingleton<HPD.Graph.Abstractions.Expressions.IGraphFunction>(counter);
        var services = collection.BuildServiceProvider();
        var graph = new GraphBuilder().WithName("counter")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("b", "b", "b")
            .Start("a")
            .From("a").To("b").When(HPD.Graph.Abstractions.Expressions.ExpressionJson.Parse("""{"equals": [{"counter": []}, 1]}"""))
            .Done()
            .Build();

        await CrashAsync(graph, services, entry => Settled(entry, "b"));
        var context = await ResumeAsync(graph, services);

        var recorded = (await JournalAsync()).OfType<ExpressionValueRecordedEntry>().ToList();
        if (deterministic)
        {
            // Nothing is recorded: each evaluation, before and after the resume, calls the function again.
            recorded.Should().BeEmpty();
            counter.Calls.Should().BeGreaterThan(2);
        }
        else
        {
            // Called once: every later evaluation, on resume too, reads the journaled result.
            recorded.Should().ContainSingle().Which.Function.Should().Be("counter");
            recorded[0].Value.GetInt32().Should().Be(1);
            counter.Calls.Should().Be(1);
            context.CompletedNodes.Should().Contain("b");
        }
    }

    [Fact]
    public async Task RunsThatShareAnExecutionIdKeepTheirOwnRecordedResults()
    {
        // Each run records into its own journal; one run ending must not take the recorder of another with the same id.
        async Task<(int Calls, IReadOnlyList<ExpressionValueRecordedEntry> Recorded)> RunAsync()
        {
            var counter = new Counter(deterministic: false);
            var store = new InMemoryGraphJournalStore();
            var collection = new ServiceCollection();
            foreach (var name in new[] { "a", "b", "c" })
                collection.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step(name, new ConcurrentDictionary<string, int>(), Returns()));
            collection.AddSingleton<HPD.Graph.Abstractions.Expressions.IGraphFunction>(counter);
            var services = collection.BuildServiceProvider();
            var condition = HPD.Graph.Abstractions.Expressions.ExpressionJson.Parse("""{"equals": [{"counter": []}, 1]}""");
            var graph = new GraphBuilder().WithName("shared")
                .AddHandlerNode("a", "a", "a")
                .AddHandlerNode("b", "b", "b")
                .AddHandlerNode("c", "c", "c")
                .Start("a")
                .From("a").To("b").When(condition).Done()
                .From("b").To("c").When(condition).Done()
                .Build();

            await ExecuteAsync(graph, services, store);
            return (counter.Calls, (await store.ReadAsync(Run)).OfType<ExpressionValueRecordedEntry>().ToList());
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(RunAsync)));

        // Every call went through the run's own recorder: one journaled result per call, numbered from 1.
        results.Should().OnlyContain(result => result.Calls == result.Recorded.Count && result.Calls > 0 &&
            result.Recorded.Select(entry => entry.Value.GetInt32()).Order().SequenceEqual(Enumerable.Range(1, result.Calls)));
    }

    [Theory]
    [InlineData("right")]
    [InlineData("tail")]
    public async Task SkipsOfAnAllSucceededJoinAreJournaled_AndAResumedRunKeepsThem(string crashAt)
    {
        // a -> left (never taken), a -> right; left, right -> join; join -> tail. join and tail join on all succeeded.
        var names = new[] { "a", "left", "right", "join", "tail" };
        var services = Services([.. names.Select(name => (name, Returns()))]);
        var graph = new GraphBuilder().WithName("join")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("left", "left", "left")
            .AddHandlerNode("right", "right", "right")
            .AddHandlerNode("join", "join", "join", node => node.JoinAllSucceeded())
            .AddHandlerNode("tail", "tail", "tail", node => node.JoinAllSucceeded())
            .Start("a")
            .From("a").To("left").When(HPD.Graph.Abstractions.Expressions.Expression.Constant(false)).Done()
            .From("a").To("right").Done()
            .From("left").To("join").Done()
            .From("right").To("join").When(HPD.Graph.Abstractions.Expressions.ExpressionJson.Parse(
                """{"equals": ["${$nodes.left.output}", "done"]}""")).Done()
            .From("join").To("tail").Done()
            .Build();

        await CrashAsync(graph, services, entry => Settled(entry, crashAt));
        var context = await ResumeAsync(graph, services);

        _runs.Should().NotContainKeys("left", "join", "tail");
        _runs["a"].Should().Be(1);
        foreach (var (node, dependency) in new[] { ("join", "left"), ("tail", "join") })
        {
            var skipped = context.Channels[$"node_result:{node}"].Get<NodeExecutionResult>()
                .Should().BeOfType<NodeExecutionResult.Skipped>().Which;
            skipped.Reason.Should().Be(SkipReason.DependencySkipped);
            skipped.Dependency.Should().Be(dependency);
        }
        var settled = (await JournalAsync()).OfType<NodeSettledEntry>().ToList();
        settled.Where(entry => entry.NodePath is "join" or "tail").Should().OnlyContain(entry => entry.Outcome == GraphNodeOutcome.Skipped);
        settled.Select(entry => entry.NodePath).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task ALoopThatFollowsUnchangedOutput_ResumesMidLoop_AndFinishesOnDone()
    {
        string[] states = ["Running", "Running", "Running", "Done"];
        Func<int, GraphContext, Task<NodeExecutionResult>> poll = (call, _) => Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
            new Dictionary<string, object> { ["state"] = states[Math.Min(call, states.Length) - 1] }, TimeSpan.Zero, new NodeExecutionMetadata()));
        var services = Services(("wait", Returns()), ("check", poll), ("done", Returns()));
        var graph = HPD.Graph.Tests.Orchestration.RuntimeFixTests.PollLoop(followUnchanged: true);

        // The process dies as the second check settles, inside the loop.
        await CrashAsync(graph, services, entry => entry is NodeSettledEntry { NodePath: "check", Iteration: 1 });
        var context = await ResumeAsync(graph, services);

        context.IsNodeComplete("done").Should().BeTrue();
        _runs["done"].Should().Be(1);
        _runs["check"].Should().Be(4, "the check in flight at the crash runs again, then the loop goes on to Done");
        var settled = (await JournalAsync()).OfType<NodeSettledEntry>().Where(entry => entry.NodePath == "check").ToList();
        settled.Select(entry => entry.Iteration).Should().Equal(0, 1, 2);
    }

    /// <summary>A journal read as if <paramref name="elapsed"/> had passed: every recorded deadline is that much earlier.</summary>
    private sealed class Later(IGraphJournalStore inner, TimeSpan elapsed) : IGraphJournalStore
    {
        public GraphJournalPersistence PersistenceCapability => inner.PersistenceCapability;

        public Task AppendAsync(string executionId, long expectedSequence, IReadOnlyList<GraphJournalEntry> entries, CancellationToken ct = default) =>
            inner.AppendAsync(executionId, expectedSequence, entries, ct);

        public async Task<IReadOnlyList<GraphJournalEntry>> ReadAsync(string executionId, long fromSequence = 0, CancellationToken ct = default) =>
            [.. (await inner.ReadAsync(executionId, fromSequence, ct)).Select(entry => entry is NodeSuspendedEntry suspended
                ? suspended with { Deadline = suspended.Deadline - elapsed, At = suspended.At - elapsed }
                : entry)];

        public Task<GraphJournalClaim?> ClaimAsync(string executionId, string owner, TimeSpan lease, CancellationToken ct = default) =>
            inner.ClaimAsync(executionId, owner, lease, ct);

        public Task<GraphJournalClaim?> RenewAsync(GraphJournalClaim claim, TimeSpan lease, CancellationToken ct = default) =>
            inner.RenewAsync(claim, lease, ct);

        public Task ReleaseAsync(GraphJournalClaim claim, CancellationToken ct = default) => inner.ReleaseAsync(claim, ct);

        public Task<IReadOnlyList<GraphJournalExecution>> ListUnfinishedAsync(string? ownerKey = null, CancellationToken ct = default) =>
            inner.ListUnfinishedAsync(ownerKey, ct);

        public Task DeleteAsync(string executionId, CancellationToken ct = default) => inner.DeleteAsync(executionId, ct);

        public Task DeleteOwnedAsync(string ownerKey, CancellationToken ct = default) => inner.DeleteOwnedAsync(ownerKey, ct);
    }

    [Fact]
    public async Task ALongLoopDelaySuspends_AResumeWaitsOutTheRest_AndTheLoopFinishesOnceItHasPassed()
    {
        string[] states = ["Running", "Running", "Running", "Done"];
        Func<int, GraphContext, Task<NodeExecutionResult>> poll = (call, _) => Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
            new Dictionary<string, object> { ["state"] = states[Math.Min(call, states.Length) - 1] }, TimeSpan.Zero, new NodeExecutionMetadata()));
        var services = Services(("wait", Returns()), ("check", poll), ("done", Returns()));
        var delay = TimeSpan.FromMinutes(1);
        var graph = HPD.Graph.Tests.Orchestration.RuntimeFixTests.PollLoop(followUnchanged: true, delay: delay);

        // The first check reports Running; the loop edge's delay is long, so the run suspends at it.
        var before = DateTimeOffset.UtcNow;
        var suspended = await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));
        suspended.NodeId.Should().Be("wait");
        suspended.Reason.Should().Be(GraphSuspensionReasons.EdgeDelay);
        suspended.Deadline.Should().BeOnOrAfter(before + delay).And.BeOnOrBefore(DateTimeOffset.UtcNow + delay);
        var recorded = (await JournalAsync()).OfType<NodeSuspendedEntry>().Should().ContainSingle().Which;
        (recorded.NodePath, recorded.Iteration, recorded.Deadline).Should().Be(("wait", 1, suspended.Deadline));
        (_runs["wait"], _runs["check"]).Should().Be((1, 1));

        // Resumed before the deadline: it waits out only what is left, the same deadline, and runs nothing.
        var again = await Assert.ThrowsAsync<GraphSuspendedException>(() => ResumeAsync(graph, services));
        again.Deadline.Should().Be(suspended.Deadline);
        (_runs["wait"], _runs["check"]).Should().Be((1, 1));
        (await JournalAsync()).OfType<NodeSuspendedEntry>().Should().ContainSingle("the remainder is not journaled again");

        // Resumed once the deadline has passed: the loop goes on at once, and suspends at each later traversal's
        // delay until the check reports Done.
        var resumes = 0;
        GraphContext? finished = null;
        while (finished is null && resumes++ < 10)
        {
            var started = DateTimeOffset.UtcNow;
            try
            {
                finished = await new GraphOrchestrator<GraphContext>(services, journalStore: new Later(_store, delay * 2))
                    .ResumeAsync(Context(graph, services));
            }
            catch (GraphSuspendedException next)
            {
                next.Reason.Should().Be(GraphSuspensionReasons.EdgeDelay);
                next.Deadline.Should().BeAfter(started + delay - TimeSpan.FromSeconds(5), "a new traversal waits the whole delay");
            }
            (DateTimeOffset.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(10), "a passed deadline is not waited for");
        }

        finished.Should().NotBeNull();
        finished!.IsNodeComplete("done").Should().BeTrue();
        (_runs["wait"], _runs["check"], _runs["done"]).Should().Be((4, 4, 1));
        resumes.Should().Be(3, "the second and third Running each suspend at the delay once more");
        (await JournalAsync()).OfType<NodeSuspendedEntry>().Select(entry => entry.Iteration).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task ADeclinedSuspensionSkipsTheNode_AndRaisesOneSkipEventOnResume()
    {
        var graph = new GraphBuilder().WithName("external")
            .AddHandlerNode("ask", "ask", "ask")
            .AddHandlerNode("use", "use", "use")
            .Start("ask")
            .From("ask").To("use").Done()
            .Build();
        var services = Services(
            ("ask", (_, _) => Task.FromResult<NodeExecutionResult>(
                NodeExecutionResult.Suspended.ForExternalTask("token-1", message: "waiting"))),
            ("use", Returns()));

        await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));
        await _store.AnswerSuspensionAsync(Run, "token-1", new GraphSuspensionAnswer { Approved = false, Reason = "no" });
        using var coordinator = new HPD.Events.Core.EventCoordinator();
        var events = new ConcurrentQueue<HPD.Events.Event>();
        using var subscription = coordinator.SubscribeAny(evt =>
        {
            events.Enqueue(evt);
            return ValueTask.CompletedTask;
        });
        var context = new GraphContext(Run, graph, services) { EventCoordinator = coordinator };
        await new GraphOrchestrator<GraphContext>(services, journalStore: _store).ResumeAsync(context);
        await Task.Delay(50);

        var skipped = events.OfType<HPD.Graph.Abstractions.Events.NodeSkippedEvent>().Should().ContainSingle(evt => evt.NodeId == "ask").Which;
        skipped.Code.Should().Be(SkipReason.ManualSkip);
        _runs.Should().NotContainKey("use");
    }

    // a -> b, with a retry policy on the edge whose condition fails until `passesFrom` checks have been made.
    private static GraphDefinition Retrying(Func<int> check, int passesFrom, int? maxRetries = null, TimeSpan? maxWait = null,
        EdgeRetryExhaustedBehavior exhausted = EdgeRetryExhaustedBehavior.FailGraph, TimeSpan? interval = null) =>
        new GraphBuilder().WithName("retry")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("b", "b", "b")
            .Start("a")
            .AddEdge("a", "b", edge => edge.WithRetryPolicy(new EdgeRetryPolicy
            {
                RetryCondition = _ => Task.FromResult(check() >= passesFrom),
                RetryInterval = interval ?? TimeSpan.FromSeconds(10),
                MaxRetries = maxRetries,
                MaxWaitTime = maxWait,
                ExhaustedBehavior = exhausted
            }))
            .Build();

    [Fact]
    public async Task AnEdgeRetryPolicyCountsItsChecksAcrossResumes_AndFailsTheRunWhenTheyRunOut()
    {
        var checks = 0;
        var graph = Retrying(() => ++checks, passesFrom: int.MaxValue, maxRetries: 2);
        var services = Services(("a", Returns()), ("b", Returns()));

        var first = await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));
        first.Reason.Should().Be(GraphSuspensionReasons.EdgeRetry);
        await Assert.ThrowsAsync<GraphSuspendedException>(() => ResumeAsync(graph, services));
        var exhausted = await Assert.ThrowsAsync<GraphEdgeRetryExhaustedException>(() => ResumeAsync(graph, services));

        exhausted.Checks.Should().Be(3, "the first check and two retries");
        checks.Should().Be(3);
        _runs.Should().NotContainKey("b");
        (await JournalAsync()).OfType<NodeSuspendedEntry>().Should().HaveCount(2);
    }

    [Fact]
    public async Task AnEdgeRetryPolicyThatSkipsItsNode_SkipsWhenItRunsOut()
    {
        var checks = 0;
        var graph = Retrying(() => ++checks, passesFrom: int.MaxValue, maxRetries: 1, exhausted: EdgeRetryExhaustedBehavior.SkipNode);
        var services = Services(("a", Returns()), ("b", Returns()));

        await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));
        var context = await ResumeAsync(graph, services);

        var skipped = context.Channels["node_result:b"].Get<NodeExecutionResult>().Should().BeOfType<NodeExecutionResult.Skipped>().Which;
        skipped.Reason.Should().Be(SkipReason.MaxAttemptsExceeded);
        _runs.Should().NotContainKey("b");
        checks.Should().Be(2);
    }

    [Fact]
    public async Task AnEdgeRetryPolicysWaitIsMeasuredFromTheFirstFailedCheck_AndCapsTheLastWait()
    {
        var checks = 0;
        var maxWait = TimeSpan.FromMinutes(1);
        var graph = Retrying(() => ++checks, passesFrom: int.MaxValue, maxWait: maxWait, interval: TimeSpan.FromMinutes(5));
        var services = Services(("a", Returns()), ("b", Returns()));

        var before = DateTimeOffset.UtcNow;
        var first = await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));
        first.Deadline.Should().BeOnOrBefore(DateTimeOffset.UtcNow + maxWait, "the wait ends when the time runs out, not after the full interval");
        first.Deadline.Should().BeOnOrAfter(before + maxWait);

        // Resumed before the time is up: still waiting.
        await Assert.ThrowsAsync<GraphSuspendedException>(() => ResumeAsync(graph, services));

        // Resumed as if two minutes had passed since the first failed check: the policy has run out.
        var resumed = new GraphOrchestrator<GraphContext>(services, journalStore: new Later(_store, TimeSpan.FromMinutes(2)));
        var exhausted = await Assert.ThrowsAsync<GraphEdgeRetryExhaustedException>(() => resumed.ResumeAsync(Context(graph, services)));
        exhausted.Waited.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(2));
        _runs.Should().NotContainKey("b");
    }

    [Fact]
    public async Task AnEdgeRetryPolicyWhoseConditionComesTrue_RunsItsNode()
    {
        var checks = 0;
        var graph = Retrying(() => ++checks, passesFrom: 3, maxRetries: 5);
        var services = Services(("a", Returns()), ("b", Returns()));

        await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));
        await Assert.ThrowsAsync<GraphSuspendedException>(() => ResumeAsync(graph, services));
        var context = await ResumeAsync(graph, services);

        context.IsNodeComplete("b").Should().BeTrue();
        _runs["b"].Should().Be(1);
        checks.Should().Be(3);
    }

    private GraphDefinition ExternalTask(out IServiceProvider services, TimeSpan? maxWait)
    {
        services = Services(
            ("ask", (_, _) => Task.FromResult<NodeExecutionResult>(
                NodeExecutionResult.Suspended.ForExternalTask("token-1", maxWait, "waiting"))),
            ("use", Returns()));
        return new GraphBuilder().WithName("external")
            .AddHandlerNode("ask", "ask", "ask")
            .AddHandlerNode("use", "use", "use")
            .Start("ask")
            .From("ask").To("use").Done()
            .Build();
    }

    [Fact]
    public async Task AnExternalTaskWithAMaximumWait_JournalsItsDeadline_AndKeepsItWhenItSuspendsAgain()
    {
        var graph = ExternalTask(out var services, TimeSpan.FromMinutes(10));

        var before = DateTimeOffset.UtcNow;
        var first = await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));
        first.Deadline.Should().BeOnOrAfter(before + TimeSpan.FromMinutes(10)).And.BeOnOrBefore(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(10));
        (await JournalAsync()).OfType<NodeSuspendedEntry>().Single().Deadline.Should().Be(first.Deadline);

        var again = await Assert.ThrowsAsync<GraphSuspendedException>(() => ResumeAsync(graph, services));
        again.Deadline.Should().Be(first.Deadline, "resuming does not start the wait over");
    }

    [Fact]
    public async Task AnExternalTaskUnansweredByItsDeadline_FailsTheNodeOnResume()
    {
        var graph = ExternalTask(out var services, TimeSpan.FromMinutes(10));
        await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));

        try
        {
            await new GraphOrchestrator<GraphContext>(services, journalStore: new Later(_store, TimeSpan.FromMinutes(20)))
                .ResumeAsync(Context(graph, services));
        }
        catch (Exception exception) when (exception is not GraphSuspendedException)
        {
            // The node's failure stops the graph.
        }

        var ask = (await JournalAsync()).OfType<NodeSettledEntry>().Single(entry => entry.NodePath == "ask");
        ask.Outcome.Should().Be(GraphNodeOutcome.Failed);
        ask.Error!.Code.Should().Be("EXTERNAL_TASK_TIMEOUT");
        _runs["ask"].Should().Be(1, "the timed-out task is not run again");
        _runs.Should().NotContainKey("use");
    }

    [Fact]
    public async Task AnExternalTaskAnsweredAfterItsDeadline_StillTakesTheAnswer()
    {
        var graph = ExternalTask(out var services, TimeSpan.FromMinutes(10));
        await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));
        await _store.AnswerSuspensionAsync(Run, "token-1", new GraphSuspensionAnswer
        {
            Outputs = new Dictionary<string, GraphJournalValue> { ["answer"] = GraphJournalValue.Of("yes") }
        });

        var context = await new GraphOrchestrator<GraphContext>(services, journalStore: new Later(_store, TimeSpan.FromMinutes(20)))
            .ResumeAsync(Context(graph, services));

        context.IsNodeComplete("use").Should().BeTrue();
    }

    [Fact]
    public async Task AnExternalTaskWithoutAMaximumWait_HasNoDeadline()
    {
        var graph = ExternalTask(out var services, maxWait: null);
        var suspended = await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));
        suspended.Deadline.Should().BeNull();
    }

    // a -> b, with a retry policy whose condition is the expression `until`.
    private static GraphDefinition RetryingUntil(string until, int? maxRetries = null,
        EdgeRetryExhaustedBehavior exhausted = EdgeRetryExhaustedBehavior.FailGraph) =>
        new GraphBuilder().WithName("until")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("b", "b", "b")
            .Start("a")
            .AddEdge("a", "b", edge => edge.WithRetryPolicy(new EdgeRetryPolicy
            {
                Until = HPD.Graph.Abstractions.Expressions.ExpressionJson.Parse(until),
                RetryInterval = TimeSpan.FromSeconds(10),
                MaxRetries = maxRetries,
                ExhaustedBehavior = exhausted
            }))
            .Build();

    private IServiceProvider ServicesWith(HPD.Graph.Abstractions.Expressions.IGraphFunction function)
    {
        var collection = new ServiceCollection();
        foreach (var name in new[] { "a", "b" })
            collection.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step(name, _runs, Returns()));
        collection.AddSingleton(function);
        return collection.BuildServiceProvider();
    }

    [Fact]
    public async Task AnUntilConditionWaitsUntilItHolds_CallingItsFunctionsAfreshEachCheck()
    {
        var counter = new Counter(deterministic: false);
        var services = ServicesWith(counter);
        var graph = RetryingUntil("""{"gte": [{"counter": []}, 3]}""");

        await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));
        await Assert.ThrowsAsync<GraphSuspendedException>(() => ResumeAsync(graph, services));
        var context = await ResumeAsync(graph, services);

        context.IsNodeComplete("b").Should().BeTrue();
        counter.Calls.Should().Be(3, "each check calls the function once, and a resume does not repeat a check");
        (await JournalAsync()).OfType<ExpressionValueRecordedEntry>().Select(entry => entry.Value.GetInt32())
            .Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task AnUntilConditionReadsTheSourcesOutputs()
    {
        var graph = RetryingUntil("""{"equals": ["${output}", "done"]}""");
        var services = Services(("a", Returns()), ("b", Returns()));

        var context = await ExecuteAsync(graph, services);

        context.IsNodeComplete("b").Should().BeTrue();
        (await JournalAsync()).OfType<NodeSuspendedEntry>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(EdgeRetryExhaustedBehavior.FailGraph)]
    [InlineData(EdgeRetryExhaustedBehavior.SkipNode)]
    public async Task AnUntilConditionThatNeverHolds_RunsOut(EdgeRetryExhaustedBehavior exhausted)
    {
        var graph = RetryingUntil("""{"equals": ["${output}", "never"]}""", maxRetries: 1, exhausted);
        var services = Services(("a", Returns()), ("b", Returns()));

        await Assert.ThrowsAsync<GraphSuspendedException>(() => ExecuteAsync(graph, services));
        if (exhausted == EdgeRetryExhaustedBehavior.FailGraph)
        {
            await Assert.ThrowsAsync<GraphEdgeRetryExhaustedException>(() => ResumeAsync(graph, services));
        }
        else
        {
            var context = await ResumeAsync(graph, services);
            context.Channels["node_result:b"].Get<NodeExecutionResult>().Should().BeOfType<NodeExecutionResult.Skipped>()
                .Which.Reason.Should().Be(SkipReason.MaxAttemptsExceeded);
        }
        _runs.Should().NotContainKey("b");
    }

    [Fact]
    public void AnUntilConditionRoundTripsThroughConfig_AndIsChecked()
    {
        var graph = RetryingUntil("""{"gte": ["${count}", 3]}""");
        var json = System.Text.Json.JsonSerializer.Serialize(new HPD.Graph.Core.Config.GraphConfigExporter().Export(graph),
            HPD.Graph.Abstractions.Serialization.GraphJsonUtilities.DefaultOptions);
        json.Should().Contain("\"until\":{\"gte\":[\"${count}\",3]}");
        var reloaded = new HPD.Graph.Core.Config.GraphConfigCompiler().Compile(
            System.Text.Json.JsonSerializer.Deserialize<HPD.Graph.Abstractions.Config.GraphConfig>(json, HPD.Graph.Abstractions.Serialization.GraphJsonUtilities.DefaultOptions)!);
        reloaded.Edges.Single(edge => edge.To == "b").RetryPolicy!.Until.Should().Be(graph.Edges.Single(edge => edge.To == "b").RetryPolicy!.Until);

        HPD.Graph.Core.Validation.GraphValidator.Validate(RetryingUntil("""{"gt": [1]}""")).Errors
            .Should().ContainSingle(error => error.Code == "EXPRESSION_ARITY" && error.Message.Contains("retry condition"));
        var delegateOnly = new GraphBuilder().WithName("d").AddHandlerNode("a", "a", "a").AddHandlerNode("b", "b", "b").Start("a")
            .AddEdge("a", "b", edge => edge.WithRetryPolicy(new EdgeRetryPolicy { RetryCondition = _ => Task.FromResult(true), RetryInterval = TimeSpan.FromSeconds(1) }))
            .Build();
        var export = () => new HPD.Graph.Core.Config.GraphConfigExporter().Export(delegateOnly);
        export.Should().Throw<NotSupportedException>().WithMessage("*Until*");
    }

    [Fact]
    public async Task AnUntilConditionCallingAnUnknownFunction_FailsWhenTheRunStarts()
    {
        var graph = RetryingUntil("""{"nope": []}""");
        var services = Services(("a", Returns()), ("b", Returns()));

        var run = () => ExecuteAsync(graph, services);

        (await run.Should().ThrowAsync<HPD.Graph.Abstractions.Expressions.ExpressionException>())
            .Which.Code.Should().Be(HPD.Graph.Abstractions.Expressions.ExpressionErrorCode.UnknownOperator);
        _runs.Should().BeEmpty();
    }
}
