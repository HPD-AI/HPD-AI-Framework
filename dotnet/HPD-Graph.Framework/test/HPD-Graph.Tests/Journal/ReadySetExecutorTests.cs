using System.Collections.Concurrent;
using FluentAssertions;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Journal;
using HPD.Graph.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Graph.Tests.Journal;

/// <summary>
/// The scheduler starts bodies through <see cref="IGraphReadySetExecutor"/>: each group of nodes made startable
/// together is handed over once, with a group id taken from the journal (proposal 009, scheduling hook).
/// </summary>
public sealed class ReadySetExecutorTests
{
    private const string Run = "run";
    private readonly InMemoryGraphJournalStore _store = new();
    private readonly ConcurrentDictionary<string, int> _runs = new();

    private sealed record Group(string GroupId, string[] Nodes, bool[] Resumed, long ReleasedBy);

    /// <summary>Records each group; runs each node unless <paramref name="decide"/> blocks it or leaves it.</summary>
    private sealed class Recording(Func<GraphReadyNode, (GraphNodeOutcome Outcome, string Reason)?>? decide = null, bool leaveAll = false)
        : IGraphReadySetExecutor
    {
        public ConcurrentQueue<Group> Groups { get; } = new();

        public Task ExecuteAsync(GraphReadySet readySet, CancellationToken cancellationToken)
        {
            Groups.Enqueue(new Group(
                readySet.GroupId,
                readySet.Nodes.Select(node => node.NodeId).Order(StringComparer.Ordinal).ToArray(),
                readySet.Nodes.OrderBy(node => node.NodeId, StringComparer.Ordinal).Select(node => node.Resumed).ToArray(),
                readySet.ReleasedBy));
            if (leaveAll)
                return Task.CompletedTask;
            var bodies = new List<Task>();
            foreach (var node in readySet.Nodes)
            {
                // Every decision is made before any body starts.
                if (decide?.Invoke(node) is { } block)
                    node.Block(block.Outcome, block.Reason, "blocked by the test");
            }

            foreach (var node in readySet.Nodes.Where(node => !node.Decided))
                bodies.Add(node.RunAsync());
            return Task.WhenAll(bodies);
        }
    }

    private sealed class Step(string name, ConcurrentDictionary<string, int> runs, Func<int, CancellationToken, Task>? body = null)
        : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => name;

        public async Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            var call = runs.AddOrUpdate(name, 1, (_, count) => count + 1);
            if (body is not null)
                await body(call, cancellationToken);
            return NodeExecutionResult.Success.Single(
                new Dictionary<string, object> { ["output"] = name }, TimeSpan.Zero, new NodeExecutionMetadata());
        }
    }

    private IServiceProvider Services(params string[] names) => Services(names.ToDictionary(name => name, _ => (Func<int, CancellationToken, Task>?)null));

    private IServiceProvider Services(Dictionary<string, Func<int, CancellationToken, Task>?> steps)
    {
        var services = new ServiceCollection();
        foreach (var (name, body) in steps)
            services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step(name, _runs, body));
        return services.BuildServiceProvider();
    }

    private static GraphDefinition Diamond() => new GraphBuilder().WithId("diamond").WithName("diamond")
        .AddHandlerNode("a", "a", "a")
        .AddHandlerNode("b", "b", "b")
        .AddHandlerNode("c", "c", "c")
        .AddHandlerNode("d", "d", "d")
        .AddEdge("START", "a").AddEdge("a", "b").AddEdge("a", "c").AddEdge("b", "d").AddEdge("c", "d").AddEdge("d", "END")
        .Build();

    private static GraphDefinition Chain() => new GraphBuilder().WithId("chain").WithName("chain")
        .AddHandlerNode("a", "a", "a")
        .AddHandlerNode("b", "b", "b")
        .AddHandlerNode("c", "c", "c")
        .AddEdge("START", "a").AddEdge("a", "b").AddEdge("b", "c").AddEdge("c", "END")
        .Build();

    private Task<GraphContext> ExecuteAsync(
        GraphDefinition graph, IServiceProvider services, IGraphReadySetExecutor executor, IGraphJournalStore? store = null) =>
        new GraphOrchestrator<GraphContext>(services, journalStore: store ?? _store, readySetExecutor: executor)
            .ExecuteAsync(new GraphContext(Run, graph, services));

    private async Task<NodeSettledEntry> SettledAsync(string path) =>
        (await _store.ReadAsync(Run)).OfType<NodeSettledEntry>().Single(entry => entry.NodePath == path);

    [Fact(Timeout = 30_000)]
    public async Task ADiamondIsHandedOverAsTheGroupsItsSettlesRelease()
    {
        var executor = new Recording();

        await ExecuteAsync(Diamond(), Services("a", "b", "c", "d"), executor);

        var a = await SettledAsync("a");
        var lastOfBAndC = Math.Max((await SettledAsync("b")).Sequence, (await SettledAsync("c")).Sequence);
        executor.Groups.Select(group => (group.GroupId, string.Join(",", group.Nodes))).Should().Equal(
            ("@0:0", "a"),
            ($"@0:{a.Sequence}", "b,c"),
            ($"@0:{lastOfBAndC}", "d"));
        executor.Groups.SelectMany(group => group.Resumed).Should().AllSatisfy(resumed => resumed.Should().BeFalse());
        _runs.Values.Should().AllSatisfy(count => count.Should().Be(1));
    }

    [Fact(Timeout = 30_000)]
    public async Task ThreeIndependentNodesAreOneGroup()
    {
        var executor = new Recording();
        var graph = new GraphBuilder().WithName("fan-out")
            .AddHandlerNode("x", "x", "x")
            .AddHandlerNode("y", "y", "y")
            .AddHandlerNode("z", "z", "z")
            .AddEdge("START", "x").AddEdge("START", "y").AddEdge("START", "z")
            .AddEdge("x", "END").AddEdge("y", "END").AddEdge("z", "END")
            .Build();

        await ExecuteAsync(graph, Services("x", "y", "z"), executor);

        executor.Groups.Should().ContainSingle().Which.Should().Match<Group>(group =>
            group.GroupId == "@0:0" && group.ReleasedBy == 0 && group.Nodes.SequenceEqual(new[] { "x", "y", "z" }));
    }

    [Fact(Timeout = 30_000)]
    public async Task ABlockedNodeSettlesSkippedWithItsReason_AndItsDependentsAreSkipped()
    {
        var executor = new Recording(node => node.NodeId == "b" ? (GraphNodeOutcome.Skipped, "test.denied") : null);

        await ExecuteAsync(Chain(), Services("a", "b", "c"), executor);

        var journal = await _store.ReadAsync(Run);
        journal.OfType<NodeStartedEntry>().Select(entry => entry.NodePath).Should().NotContain("b", "a blocked body never starts");
        var b = await SettledAsync("b");
        b.Outcome.Should().Be(GraphNodeOutcome.Skipped);
        b.Error!.Code.Should().Be("test.denied");
        b.Error.Message.Should().Be("blocked by the test");
        (await SettledAsync("c")).Outcome.Should().Be(GraphNodeOutcome.Skipped, "c needs b to succeed");
        _runs.Keys.Should().Equal("a");
        journal[^1].Should().BeOfType<ExecutionEndedEntry>().Which.Status.Should().Be(GraphExecutionStatus.Succeeded);
    }

    [Fact(Timeout = 30_000)]
    public async Task ABlockedNodeThatFailsFailsTheRunThroughItsErrorPolicy()
    {
        var executor = new Recording(node => node.NodeId == "b" ? (GraphNodeOutcome.Failed, "test.refused") : null);

        await Assert.ThrowsAnyAsync<Exception>(() => ExecuteAsync(Chain(), Services("a", "b", "c"), executor));

        var b = await SettledAsync("b");
        b.Outcome.Should().Be(GraphNodeOutcome.Failed);
        b.Error!.Code.Should().Be("test.refused");
        _runs.Keys.Should().Equal("a");
        (await _store.ReadAsync(Run))[^1].Should().BeOfType<ExecutionEndedEntry>().Which.Status.Should().Be(GraphExecutionStatus.Failed);
    }

    [Fact(Timeout = 30_000)]
    public async Task ANodeTheExecutorNeitherRunsNorBlocksSettlesFailed()
    {
        var executor = new Recording(leaveAll: true);

        await Assert.ThrowsAnyAsync<Exception>(() => ExecuteAsync(Chain(), Services("a", "b", "c"), executor));

        var a = await SettledAsync("a");
        a.Outcome.Should().Be(GraphNodeOutcome.Failed);
        a.Error!.Code.Should().Be(GraphReadyNode.NotRunReason);
        _runs.Should().BeEmpty();
    }

    [Fact(Timeout = 30_000)]
    public async Task ANodeCanBeRunOrBlockedOnlyOnce()
    {
        Exception? second = null;
        var executor = new DelegateExecutor(async set =>
        {
            foreach (var node in set.Nodes)
            {
                var run = node.RunAsync();
                second = Record.Exception(() => node.Block(GraphNodeOutcome.Skipped, "late"));
                await run;
            }
        });

        await ExecuteAsync(Chain(), Services("a", "b", "c"), executor);

        second.Should().BeOfType<InvalidOperationException>();
        _runs.Keys.Order().Should().Equal("a", "b", "c");
    }

    [Fact(Timeout = 30_000)]
    public async Task GroupIdsAreTheSameAfterAResume()
    {
        var cStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRunOver = false;
        var services = Services(new Dictionary<string, Func<int, CancellationToken, Task>?>
        {
            ["a"] = null,
            // b settles (and the process dies) only once c's start is journaled and its body is running.
            ["b"] = (_, ct) => Volatile.Read(ref firstRunOver) ? Task.CompletedTask : cStarted.Task.WaitAsync(ct),
            // c is still running when the process dies; it finishes when it runs again.
            ["c"] = (_, ct) =>
            {
                if (Volatile.Read(ref firstRunOver))
                    return Task.CompletedTask;
                cStarted.TrySetResult();
                return Task.Delay(Timeout.Infinite, ct);
            },
            ["d"] = null
        });
        var first = new Recording();
        var crashing = new CrashingStore(_store, entry => entry is NodeSettledEntry { NodePath: "b" });

        await Assert.ThrowsAsync<GraphJournalAppendException>(() => ExecuteAsync(Diamond(), services, first, crashing));
        Volatile.Write(ref firstRunOver, true);

        var resumed = new Recording();
        await new GraphOrchestrator<GraphContext>(services, journalStore: _store, readySetExecutor: resumed)
            .ResumeAsync(new GraphContext(Run, Diamond(), services));

        var a = await SettledAsync("a");
        first.Groups.Select(group => group.GroupId).Should().Equal("@0:0", $"@0:{a.Sequence}");
        var again = resumed.Groups.First();
        again.GroupId.Should().Be($"@0:{a.Sequence}", "the group b and c were released in keeps its id");
        again.Nodes.Should().Equal("b", "c");
        again.Resumed.Should().Equal(true, true);
        _runs["a"].Should().Be(1);
        resumed.Groups.Last().Nodes.Should().Equal("d");
    }

    private sealed class DelegateExecutor(Func<GraphReadySet, Task> execute) : IGraphReadySetExecutor
    {
        public Task ExecuteAsync(GraphReadySet readySet, CancellationToken cancellationToken) => execute(readySet);
    }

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
}
