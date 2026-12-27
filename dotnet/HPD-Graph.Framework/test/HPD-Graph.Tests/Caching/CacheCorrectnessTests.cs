using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Events;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Artifacts;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Caching;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Graph.Tests.Caching;

/// <summary>A result is reused while nothing behind it changed, and never after something did.</summary>
public class CacheCorrectnessTests
{
    private static readonly ArtifactKey Model = ArtifactKey.FromPath("model");

    // ===== What makes a step run again =====

    [Fact]
    public async Task ChangedSetting_RunsTheStep_AndUndoingItDoesNot()
    {
        var bench = new Bench(new Step("train", (_, _) => new() { ["model"] = "m" }));

        await bench.Run(Train(trees: 10));
        await bench.Run(Train(trees: 500));
        await bench.Run(Train(trees: 10));

        Assert.Equal(2, bench["train"].Runs);
    }

    [Fact]
    public async Task ChangedSetting_RunsOnlyThatStepAndTheOnesAfterIt()
    {
        var bench = new Bench(Load(), new Step("train", (_, _) => new() { ["model"] = "m" }), new Step("test", (_, _) => new() { ["score"] = 1 }));
        GraphDefinition Graph(int trees) => new GraphBuilder().WithId("g").WithName("g")
            .AddHandlerNode("load", "load", "load")
            .AddHandlerNode("train", "train", "train", n => n.WithConfig("trees", trees))
            .AddHandlerNode("test", "test", "test")
            .Start("load").From("load").To("train").Done().From("train").To("test").Done().Build();

        await bench.Run(Graph(10));
        await bench.Run(Graph(500));

        Assert.Equal((1, 2, 2), (bench["load"].Runs, bench["train"].Runs, bench["test"].Runs));
    }

    [Fact]
    public async Task ChangedData_RunsTheStep_AndUnchangedDataDoesNot()
    {
        var data = "monday";
        var bench = new Bench(new DataStep("load", _ => data, _ => new() { ["rows"] = data }));
        var graph = One("load");

        await bench.Run(graph);
        await bench.Run(graph);
        Assert.Equal(1, bench["load"].Runs);

        data = "tuesday";
        var context = await bench.Run(graph);
        Assert.Equal(2, bench["load"].Runs);
        Assert.Equal("tuesday", Output(context, "load", "rows"));
    }

    [Fact]
    public async Task NoDataVersion_IsRefused()
    {
        var bench = new Bench(new DataStep("load", _ => null!, _ => new()));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => bench.Run(One("load")));

        Assert.Contains("reported no data version", error.ToString());
    }

    [Fact]
    public async Task TextAndNumber_AreDifferentInputs()
    {
        var bench = new Bench(new Step("load", (_, _) => new() { ["x"] = 1 }));

        await bench.Run(One("load"), c => c.Channels["input:id"].Set("1"));
        await bench.Run(One("load"), c => c.Channels["input:id"].Set(1));

        Assert.Equal(2, bench["load"].Runs);
    }

    [Fact]
    public async Task ResultOnAnotherPort_IsNotLost()
    {
        var bench = new Bench(new RouteStep("route"), new Step("after", (_, _) => new() { ["x"] = 1 }));
        var graph = new GraphBuilder().WithId("r").WithName("r")
            .AddHandlerNode("route", "route", "route", n => n.WithOutputPorts(2))
            .AddHandlerNode("after", "after", "after")
            .Start("route").AddEdge("route", "after", e => e.FromPort(1)).Build();

        await bench.Run(graph);
        var second = await bench.Run(graph);

        Assert.True(second.Channels.Contains("node_output:route:port:1"));
    }

    [Fact]
    public async Task RequiredArtifact_WithoutAnEdge_IsPartOfTheFingerprint()
    {
        var bench = new Bench(new Step("train", (_, _) => new() { ["model"] = "m" }), new Step("test", (_, _) => new() { ["score"] = 1 }));
        GraphDefinition Graph(int trees) => new GraphBuilder().WithId("g").WithName("g")
            .AddHandlerNode("train", "train", "train", n => n.WithConfig("trees", trees).WithProducesArtifact(Model))
            .AddHandlerNode("test", "test", "test", n => n.WithRequiresArtifacts(Model))
            .Start("train", "test").Build();

        await bench.Run(Graph(10));
        await bench.Run(Graph(500));

        Assert.Equal(2, bench["test"].Runs);
    }

    // ===== Incremental runs =====

    [Fact]
    public async Task Incremental_StepAfterUnchangedOnes_StillGetsItsInputs()
    {
        var bench = new Bench(Load(), new Step("train", (i, _) => new() { ["model"] = $"trained on {i.GetAll().GetValueOrDefault("load.rows")}" })) { Incremental = true };
        GraphDefinition Graph(int trees) => new GraphBuilder().WithId("g").WithName("g")
            .AddHandlerNode("load", "load", "load")
            .AddHandlerNode("train", "train", "train", n => n.WithConfig("trees", trees))
            .Start("load").From("load").To("train").Done().Build();

        await bench.Run(Graph(10));
        await bench.Run(Graph(10));
        Assert.Equal((1, 1), (bench["load"].Runs, bench["train"].Runs));

        var context = await bench.Run(Graph(500));

        Assert.Equal((1, 2), (bench["load"].Runs, bench["train"].Runs));
        Assert.Equal("trained on 100 rows", Output(context, "train", "model"));
    }

    [Fact]
    public async Task Incremental_NoticesChangedData()
    {
        var data = "monday";
        var bench = new Bench(new DataStep("load", _ => data, _ => new() { ["rows"] = data }), new Step("train", (_, _) => new() { ["model"] = "m" })) { Incremental = true };
        var graph = new GraphBuilder().WithId("g").WithName("g")
            .AddHandlerNode("load", "load", "load").AddHandlerNode("train", "train", "train")
            .Start("load").From("load").To("train").Done().Build();

        await bench.Run(graph);
        data = "tuesday";
        await bench.Run(graph);
        await bench.Run(graph);

        Assert.Equal((2, 2), (bench["load"].Runs, bench["train"].Runs));
    }

    [Fact]
    public async Task Incremental_NoticesInputsThatWereTakenAway()
    {
        var bench = new Bench(new Step("load", (i, _) => new() { ["rows"] = i.GetAll().Count })) { Incremental = true };

        await bench.Run(One("load"), c => c.Channels["input:file"].Set("a.csv"));
        await bench.Run(One("load"), c => c.Channels["input:file"].Set("a.csv"));
        Assert.Equal(1, bench["load"].Runs);
        await bench.Run(One("load"));

        Assert.Equal(2, bench["load"].Runs);
    }

    // ===== Asking for an artifact =====

    [Fact]
    public async Task Materialize_ReusesWhatIsUpToDate_AndNoticesASettingAndData()
    {
        var data = "monday";
        var bench = new Bench(new DataStep("train", _ => data, _ => new() { ["model"] = data }));

        var first = await bench.Orchestrator.MaterializeAsync<string>(Train(10), Model);
        var again = await bench.Orchestrator.MaterializeAsync<string>(Train(10), Model);
        Assert.Equal((1, first.Version), (bench["train"].Runs, again.Version));

        await bench.Orchestrator.MaterializeAsync<string>(Train(500), Model);
        Assert.Equal(2, bench["train"].Runs);

        data = "tuesday";
        var changed = await bench.Orchestrator.MaterializeAsync<string>(Train(500), Model);
        Assert.Equal((3, "tuesday"), (bench["train"].Runs, changed.Value));
        Assert.NotEqual(first.Version, changed.Version);
    }

    [Fact]
    public async Task Materialize_ReusesWhatARunOfTheGraphMade()
    {
        var bench = new Bench(new Step("train", (_, _) => new() { ["model"] = "m" }));

        await bench.Run(Train(10));
        var artifact = await bench.Orchestrator.MaterializeAsync<string>(Train(10), Model);

        Assert.Equal((1, "m"), (bench["train"].Runs, artifact.Value));
        Assert.Equal(await bench.Registry.GetLatestVersionAsync(Model), artifact.Version);
    }

    [Fact]
    public async Task ForceRecompute_RunsEverything()
    {
        var bench = new Bench(new Step("train", (_, _) => new() { ["model"] = "m" }));

        await bench.Orchestrator.MaterializeAsync<string>(Train(10), Model);
        await bench.Orchestrator.MaterializeAsync<string>(Train(10), Model, options: new() { ForceRecompute = true });

        Assert.Equal(2, bench["train"].Runs);
    }

    [Fact]
    public async Task ReusedArtifact_KeepsItsScoresAndWhenItWasMade()
    {
        var bench = new Bench(new Step("train", (_, _) => new() { ["model"] = "m" }) { Metrics = new() { ["auc"] = 0.91 } });

        var first = await bench.Orchestrator.MaterializeAsync<string>(Train(10), Model);
        var again = await bench.Orchestrator.MaterializeAsync<string>(Train(10), Model);

        Assert.Equal(0.91, first.Metadata!["auc"]);
        Assert.Equal(0.91, again.Metadata!["auc"]);
        Assert.False(again.Metadata.ContainsKey("CacheHit"));
        Assert.Equal((first.CreatedAt, first.ExecutionId), (again.CreatedAt, again.ExecutionId));
    }

    [Fact]
    public async Task MaterializeMany_RunsWhatTheyShareOnce_AndReusesIt()
    {
        var bench = new Bench(Load(), new Step("train", (i, _) => new() { ["model"] = i.GetAll().Count }));
        var small = ArtifactKey.FromPath("small");
        var large = ArtifactKey.FromPath("large");
        var graph = new GraphBuilder().WithId("g").WithName("g").AddHandlerNode("load", "load", "load")
            .AddHandlerNode("a", "a", "train", n => n.WithProducesArtifact(small))
            .AddHandlerNode("b", "b", "train", n => n.WithProducesArtifact(large))
            .Start("load").From("load").To("a", "b").Done().Build();

        await bench.Orchestrator.MaterializeManyAsync(graph, [small, large]);
        var made = await bench.Orchestrator.MaterializeManyAsync(graph, [small, large]);

        Assert.Equal((1, 2, 2), (bench["load"].Runs, bench["train"].Runs, made.Count));
    }

    // ===== Slices of data =====

    [Fact]
    public async Task Backfill_RunsOnlyTheSliceWhoseDataChanged()
    {
        var data = new Dictionary<string, string> { ["mon"] = "1", ["tue"] = "1" };
        var bench = new Bench(new DataStep("train", c => data[c.CurrentPartition!.ToString()], c => new() { ["model"] = $"{c.CurrentPartition}:{data[c.CurrentPartition!.ToString()]}" }));
        var graph = Partitioned("mon", "tue");

        var first = await Backfill(bench, graph, "mon", "tue");
        var second = await Backfill(bench, graph, "mon", "tue");
        data["tue"] = "2";
        var third = await Backfill(bench, graph, "mon", "tue");

        Assert.Equal([(2, 0), (0, 2), (1, 1)], new[] { first, second, third }.Select(done => (done.SuccessfulPartitions, done.SkippedPartitions)));
        Assert.Equal(3, bench["train"].Runs);
    }

    [Fact]
    public async Task RunOverAllSlices_AndBackfill_ShareResults()
    {
        var bench = new Bench(new Step("train", (_, c) => new() { ["model"] = c.CurrentPartition!.ToString() }));

        await bench.Run(Partitioned("mon", "tue"));
        // A day added in front moves the others along; they are still the same days.
        await bench.Run(Partitioned("sun", "mon", "tue"));
        Assert.Equal(3, bench["train"].Runs);

        var done = await Backfill(bench, Partitioned("sun", "mon", "tue"), "sun", "mon", "tue");
        Assert.Equal((3, 3), (bench["train"].Runs, done.SkippedPartitions));
    }

    [Fact]
    public async Task RunOverAllSlices_NoticesAChangeBeforeThem()
    {
        var bench = new Bench(Load(), new Step("train", (_, _) => new() { ["model"] = "m" }));
        GraphDefinition Graph(string file) => new GraphBuilder().WithId("g").WithName("g")
            .AddHandlerNode("load", "load", "load", n => n.WithConfig("file", file))
            .AddHandlerNode("train", "train", "train", n => n.WithPartitions(StaticPartitionDefinition.FromKeys("mon", "tue")))
            .Start("load").From("load").To("train").Done().Build();

        await bench.Run(Graph("a.csv"));
        await bench.Run(Graph("a.csv"));
        Assert.Equal(2, bench["train"].Runs);
        await bench.Run(Graph("b.csv"));

        Assert.Equal(4, bench["train"].Runs);
    }

    // ===== Helpers =====

    private static GraphDefinition Train(int trees) => new GraphBuilder().WithId("g").WithName("g")
        .AddHandlerNode("train", "train", "train", n => n.WithConfig("trees", trees).WithProducesArtifact(Model))
        .Start("train").Build();

    private static GraphDefinition Partitioned(params string[] keys) => new GraphBuilder().WithId("g").WithName("g")
        .AddHandlerNode("train", "train", "train", n => n.WithProducesArtifact(Model).WithPartitions(StaticPartitionDefinition.FromKeys(keys)))
        .Start("train").Build();

    private static GraphDefinition One(string id) =>
        new GraphBuilder().WithId("g").WithName("g").AddHandlerNode(id, id, id).Start(id).Build();

    private static Step Load() => new("load", (_, _) => new() { ["rows"] = "100 rows" });

    private static object? Output(GraphContext context, string node, string name) =>
        context.Channels[$"node_output:{node}:port:0"].Get<Dictionary<string, object>>()?[name];

    private static async Task<BackfillCompletedEvent> Backfill(Bench bench, GraphDefinition graph, params string[] keys)
    {
        BackfillCompletedEvent? completed = null;
        await foreach (var item in bench.Orchestrator.BackfillAsync<string>(graph, Model, keys.Select(key => (PartitionKey)key)))
            completed = item as BackfillCompletedEvent ?? completed;
        return completed!;
    }

    private sealed class Bench
    {
        private readonly Dictionary<string, Step> _steps;
        private readonly IServiceProvider _services;
        private readonly InMemoryNodeCacheStore _cache = new();
        private readonly InMemoryGraphSnapshotStore _snapshots = new();
        private int _runs;

        internal Bench(params Step[] steps)
        {
            _steps = steps.ToDictionary(step => step.HandlerName);
            var services = new ServiceCollection();
            foreach (var step in steps)
                services.AddSingleton<IGraphNodeHandler<GraphContext>>(step);
            _services = services.BuildServiceProvider();
        }

        internal bool Incremental { get; init; }

        internal InMemoryArtifactRegistry Registry { get; } = new();

        internal Step this[string name] => _steps[name];

        // A new one each time, as after a restart: what is reused comes from the stores.
        internal GraphOrchestrator<GraphContext> Orchestrator
        {
            get
            {
                var fingerprints = new HierarchicalFingerprintCalculator();
                return new GraphOrchestrator<GraphContext>(_services, _cache, fingerprints,
                    affectedNodeDetector: Incremental ? new AffectedNodeDetector(fingerprints) : null,
                    snapshotStore: Incremental ? _snapshots : null,
                    artifactRegistry: Registry);
            }
        }

        internal async Task<GraphContext> Run(GraphDefinition graph, Action<GraphContext>? prepare = null)
        {
            var context = new GraphContext($"run-{++_runs}", graph, _services);
            prepare?.Invoke(context);
            await Orchestrator.ExecuteAsync(context);
            return context;
        }
    }

    private class Step(string name, Func<HandlerInputs, GraphContext, Dictionary<string, object>> work) : IGraphNodeHandler<GraphContext>
    {
        private int _runs;

        public string HandlerName => name;

        internal int Runs => _runs;

        internal Dictionary<string, object>? Metrics { get; init; }

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _runs);
            return Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
                work(inputs, context), TimeSpan.Zero, new NodeExecutionMetadata { CustomMetrics = Metrics }));
        }
    }

    private sealed class DataStep(string name, Func<GraphContext, string> version, Func<GraphContext, Dictionary<string, object>> work)
        : Step(name, (_, context) => work(context)), IGraphNodeDataVersion<GraphContext>
    {
        public ValueTask<string> GetDataVersionAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(version(context));
    }

    private sealed class RouteStep(string name) : Step(name, (_, _) => new()), IGraphNodeHandler<GraphContext>
    {
        Task<NodeExecutionResult> IGraphNodeHandler<GraphContext>.ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken) =>
            Task.FromResult<NodeExecutionResult>(new NodeExecutionResult.Success(
                new Dictionary<int, Dictionary<string, object>> { [1] = new() { ["to"] = "one" } }, TimeSpan.Zero, new NodeExecutionMetadata()));
    }
}
