using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Caching;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Journal;
using HPD.Graph.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Graph.Tests.Execution;

/// <summary>
/// A node is given values of the types the node before it returned: whichever of several consumers it is, and also when
/// the execution was resumed from its journal in between.
/// </summary>
public sealed class ValueTypesBetweenNodesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hpd-graph-types-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class Train : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => "train";

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default) =>
            Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
                new Dictionary<string, object>
                {
                    ["score"] = 3.14, ["whole"] = 5.0, ["nan"] = double.NaN, ["price"] = 1.50m, ["rows"] = 7L,
                    ["losses"] = new List<double> { 0.5, 1.0 }, ["weights"] = new[] { 1f, 2.5f },
                    ["byClass"] = new Dictionary<string, double> { ["cat"] = 1.0 },
                },
                TimeSpan.Zero, new NodeExecutionMetadata()));
    }

    private sealed class Report(ConcurrentBag<string> seen) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => "report";

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            // Asking for another type than the value has is an error.
            inputs.Get<double>("train.score").Should().Be(3.14);
            inputs.Get<double>("train.whole").Should().Be(5);
            inputs.Get<double>("train.nan").Should().Be(double.NaN);
            inputs.Get<decimal>("train.price").Should().Be(1.50m);
            inputs.Get<long>("train.rows").Should().Be(7);
            inputs.Get<List<double>>("train.losses").Should().Equal(0.5, 1.0);
            inputs.Get<float[]>("train.weights").Should().Equal(1f, 2.5f);
            inputs.Get<Dictionary<string, double>>("train.byClass")["cat"].Should().Be(1);
            seen.Add(context.CurrentNodeId ?? "?");
            return Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
                new Dictionary<string, object>(), TimeSpan.Zero, new NodeExecutionMetadata()));
        }
    }

    // What a process that dies while a node runs leaves: the store takes nothing after the first node has settled.
    private sealed class DyingStore(IGraphJournalStore inner) : IGraphJournalStore
    {
        private bool _dead;

        public GraphJournalPersistence PersistenceCapability => inner.PersistenceCapability;

        public Task AppendAsync(string executionId, long expectedSequence, IReadOnlyList<GraphJournalEntry> entries, CancellationToken ct = default)
        {
            _dead |= entries.OfType<NodeSettledEntry>().Any(entry => entry.NodePath != "train");
            return _dead ? throw new IOException("died") : inner.AppendAsync(executionId, expectedSequence, entries, ct);
        }

        public Task<IReadOnlyList<GraphJournalEntry>> ReadAsync(string executionId, long fromSequence = 0, CancellationToken ct = default) => inner.ReadAsync(executionId, fromSequence, ct);
        public Task<GraphJournalClaim?> ClaimAsync(string executionId, string owner, TimeSpan lease, CancellationToken ct = default) => inner.ClaimAsync(executionId, owner, lease, ct);
        public Task<GraphJournalClaim?> RenewAsync(GraphJournalClaim claim, TimeSpan lease, CancellationToken ct = default) => inner.RenewAsync(claim, lease, ct);
        public Task ReleaseAsync(GraphJournalClaim claim, CancellationToken ct = default) => inner.ReleaseAsync(claim, ct);
        public Task<IReadOnlyList<GraphJournalExecution>> ListUnfinishedAsync(string? ownerKey = null, CancellationToken ct = default) => inner.ListUnfinishedAsync(ownerKey, ct);
        public Task DeleteAsync(string executionId, CancellationToken ct = default) => inner.DeleteAsync(executionId, ct);
        public Task DeleteOwnedAsync(string ownerKey, CancellationToken ct = default) => inner.DeleteOwnedAsync(ownerKey, ct);
    }

    private static Abstractions.Graph.Graph Graph() => new GraphBuilder().WithId("types").WithName("types")
        .AddHandlerNode("train", "train", "train")
        .AddHandlerNode("first", "first", "report")
        .AddHandlerNode("second", "second", "report")
        .Start("train")
        .From("train").To("first", "second").Done()
        .Build();

    private static IServiceProvider Services(ConcurrentBag<string> seen) => new ServiceCollection()
        .AddSingleton<IGraphNodeHandler<GraphContext>>(new Train())
        .AddSingleton<IGraphNodeHandler<GraphContext>>(new Report(seen))
        .BuildServiceProvider();

    [Theory]
    [InlineData(CloningPolicy.LazyClone)]
    [InlineData(CloningPolicy.AlwaysClone)]
    [InlineData(CloningPolicy.NeverClone)]
    public async Task EveryConsumerIsGivenTheTypesTheNodeReturned(CloningPolicy policy)
    {
        var seen = new ConcurrentBag<string>();
        var services = Services(seen);

        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(new GraphContext("run", Graph() with { CloningPolicy = policy }, services));

        seen.Should().HaveCount(2);
    }

    [Fact]
    public async Task ACachedExecutionGivesTheTypesTheNodeReturned()
    {
        var seen = new ConcurrentBag<string>();
        var services = Services(seen);
        var cache = new InMemoryNodeCacheStore();

        for (var run = 0; run < 2; run++)
        {
            await new GraphOrchestrator<GraphContext>(services, cacheStore: cache, fingerprintCalculator: new HierarchicalFingerprintCalculator())
                .ExecuteAsync(new GraphContext($"run-{run}", Graph(), services));
        }

        seen.Should().HaveCount(2, "the second execution settles from the cache");
    }

    [Theory, InlineData("memory"), InlineData("json")]
    public async Task AResumedExecutionGivesTheTypesTheNodeReturned(string kind)
    {
        IGraphJournalStore store = kind == "memory" ? new InMemoryGraphJournalStore() : new JsonGraphJournalStore(_root);
        var seen = new ConcurrentBag<string>();
        var services = Services(seen);
        await Assert.ThrowsAsync<GraphJournalAppendException>(() =>
            new GraphOrchestrator<GraphContext>(services, journalStore: new DyingStore(store)).ExecuteAsync(new GraphContext("run", Graph(), services)));
        seen.Clear();

        await new GraphOrchestrator<GraphContext>(services, journalStore: store).ResumeAsync(new GraphContext("run", Graph(), services));

        seen.Should().HaveCount(2);
    }

    [Fact]
    public void JournalValues_AreReadAsWritten_AndPlainJsonStaysPlain()
    {
        object? Journaled(object? value) =>
            GraphJournalValue.FromJson(GraphJournalValue.Of(value).ToJson()).ToObject();

        Journaled(3.14).Should().BeOfType<double>().And.Be(3.14);
        Journaled(DayOfWeek.Friday).Should().Be("Friday");
        Journaled(new HashSet<double> { 1.0 }).Should().BeOfType<List<object>>().Which.Should().Equal(1.0);
        var json = JsonSerializer.SerializeToElement(new[] { 1.5 });
        Journaled(json).Should().BeOfType<JsonElement>().Which.GetRawText().Should().Be("[1.5]");

        // A value that only looks like one with a type is a dictionary as before.
        var alike = new Dictionary<string, object> { ["$type"] = "double", ["$value"] = "1" };
        Journaled(alike).Should().BeEquivalentTo(alike);
        GraphJournalValue.FromJson(JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["$type"] = "car", ["$value"] = "red" }))
            .ToObject().Should().BeOfType<Dictionary<string, object>>().Which["$type"].Should().Be("car");
    }

    [Fact]
    public void PortOutputs_KeepTypes()
    {
        var ports = new PortOutputs()
            .Add(0, (object)new Dictionary<string, object> { ["score"] = 3.14 })
            .Add(1, new Dictionary<string, double> { ["auc"] = 1.0 });

        var result = NodeExecutionResult.Success.WithPorts(ports, TimeSpan.Zero, new NodeExecutionMetadata());

        result.PortOutputs[0]["score"].Should().Be(3.14);
        result.PortOutputs[1]["auc"].Should().Be(1.0);
        var notADictionary = () => new PortOutputs().Add(0, 5);
        notADictionary.Should().Throw<InvalidOperationException>().WithMessage("*must be a graph JSON object*");
    }
}
