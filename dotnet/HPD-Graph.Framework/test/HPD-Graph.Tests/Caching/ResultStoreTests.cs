using HPD.Base;
using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Caching;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Base;
using HPD.Graph.Core.Artifacts;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Caching;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using HPD.Graph.Tests.V21;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Graph.Tests.Caching;

/// <summary>The stores of results do the same in memory and in HPD.Base, and those in Base outlive the process.</summary>
public sealed class ResultStoreTests : IAsyncLifetime
{
    private static readonly ArtifactKey Model = ArtifactKey.FromPath("shop", "model");
    private static readonly DateTimeOffset Noon = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"hpd-graph-results-{Guid.NewGuid():N}.db");
    private readonly List<ServiceProvider> _hosts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
            await host.DisposeAsync();
        foreach (var file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_file) + "*"))
            File.Delete(file);
    }

    private async Task<IBaseSessionFactory> SessionsAsync()
    {
        if (_hosts.Count == 0)
            _hosts.Add(await BaseGraphTestHost.CreateAsync());
        return _hosts[0].GetRequiredService<IBaseSessionFactory>();
    }

    private async Task<IArtifactRegistry> RegistryAsync(string kind) =>
        kind == "memory" ? new InMemoryArtifactRegistry() : new BaseArtifactRegistry(await SessionsAsync());

    private async Task<INodeCacheStore> CacheAsync(string kind) =>
        kind == "memory" ? new InMemoryNodeCacheStore() : new BaseNodeCacheStore(await SessionsAsync());

    private async Task<IGraphSnapshotStore> SnapshotsAsync(string kind) =>
        kind == "memory" ? new InMemoryGraphSnapshotStore() : new BaseGraphSnapshotStore(await SessionsAsync());

    private static ArtifactMetadata Made(int day, string node = "train") =>
        new() { CreatedAt = Noon.AddDays(day), InputVersions = new Dictionary<ArtifactKey, string>(), ProducedByNodeId = node, ExecutionId = "run" };

    // ===== Artifacts =====

    [Theory, InlineData("memory"), InlineData("base")]
    public async Task Artifact_IsReadBackAsItWasRegistered(string kind)
    {
        var registry = await RegistryAsync(kind);
        var rows = new ArtifactKey { Path = ["shop", "rows"], Partition = new PartitionKey { Dimensions = ["2026", "eu|west"] } };
        await registry.RegisterAsync(Model, "v1", Made(0) with
        {
            InputVersions = new Dictionary<ArtifactKey, string> { [rows] = "r7" },
            CustomMetadata = new Dictionary<string, object> { ["auc"] = 0.5, ["rows"] = 3_000_000_000L, ["learner"] = "trees" }
        });

        var read = await registry.GetMetadataAsync(Model, "v1");

        Assert.Equal("v1", await registry.GetLatestVersionAsync(Model));
        Assert.Equal((Noon, "train", "run"), (read!.CreatedAt, read.ProducedByNodeId, read.ExecutionId));
        Assert.Equal([(object)0.5, 3_000_000_000L, "trees"], new[] { "auc", "rows", "learner" }.Select(name => read.CustomMetadata![name]));
        Assert.Equal("r7", (await registry.GetLineageAsync(Model, "v1"))[rows]);
        Assert.Null(await registry.GetMetadataAsync(Model, "v2"));
        Assert.Null(await registry.GetLatestVersionAsync(rows));
    }

    [Theory, InlineData("memory"), InlineData("base")]
    public async Task Partitions_HaveVersionsOfTheirOwn(string kind)
    {
        var registry = await RegistryAsync(kind);
        foreach (var (store, day) in new[] { ("a", 0), ("b", -1), ("c", -2) })
            await registry.RegisterAsync(Model with { Partition = store }, "v", Made(day));

        Assert.Equal(0, await registry.PruneOldVersionsAsync(Model with { Partition = "a" }, RetentionPolicy.KeepLast(1)));

        Assert.Equal(Noon.AddDays(-1), (await registry.GetMetadataAsync(Model with { Partition = "b" }, "v"))!.CreatedAt);
        Assert.Equal("v", await registry.GetLatestVersionAsync(Model, "c"));
        Assert.Null(await registry.GetLatestVersionAsync(Model));
        Assert.Equal([Model], await registry.ListArtifactsAsync().ToListAsync());
        Assert.Equal(["train"], await registry.GetProducingNodeIdsAsync(Model));
    }

    [Theory, InlineData("memory"), InlineData("base")]
    public async Task Prune_KeepsTheNewest_AndTheLatestThoughItIsOld(string kind)
    {
        var registry = await RegistryAsync(kind);
        for (var day = 1; day <= 4; day++)
            await registry.RegisterAsync(Model, $"v{day}", Made(day));
        await registry.RegisterAsync(Model, "v1", Made(1));

        Assert.Equal(2, await registry.PruneOldVersionsAsync(Model, RetentionPolicy.KeepLast(2)));

        Assert.Equal("v1", await registry.GetLatestVersionAsync(Model));
        var kept = new List<string>();
        foreach (var version in new[] { "v1", "v2", "v3", "v4" })
        {
            if (await registry.GetMetadataAsync(Model, version) is not null)
                kept.Add(version);
        }
        Assert.Equal(["v1", "v4"], kept);
    }

    [Theory, InlineData("memory"), InlineData("base")]
    public async Task TwoProducers_AreRefused(string kind)
    {
        var registry = await RegistryAsync(kind);
        await registry.RegisterAsync(Model, "v1", Made(0, "one"));
        await registry.RegisterAsync(Model, "v2", Made(0, "two"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.GetProducingNodeIdsAsync(Model));
    }

    [Theory, InlineData("memory"), InlineData("base")]
    public async Task Lock_IsHeldByOne_PerPartition(string kind)
    {
        var registry = await RegistryAsync(kind);
        var first = await registry.TryAcquireMaterializationLockAsync(Model, "a", TimeSpan.Zero);

        Assert.NotNull(first);
        Assert.Null(await registry.TryAcquireMaterializationLockAsync(Model, "a", TimeSpan.FromMilliseconds(80)));
        await using (var other = await registry.TryAcquireMaterializationLockAsync(Model, "b", TimeSpan.Zero))
            Assert.NotNull(other);

        var waiting = registry.TryAcquireMaterializationLockAsync(Model, "a", TimeSpan.FromSeconds(20));
        await first.DisposeAsync();
        await using var next = await waiting;
        Assert.NotNull(next);
        Assert.Empty(await registry.ListArtifactsAsync().ToListAsync());
    }

    [Fact]
    public async Task Lock_OfAProcessThatDied_LetsGo()
    {
        var sessions = await SessionsAsync();
        // Its clock stands still, so it never renews: as a process that is gone.
        var died = await new BaseArtifactRegistry(sessions, new StoppedTime(DateTimeOffset.UtcNow.AddSeconds(-50)))
            .TryAcquireMaterializationLockAsync(Model, null, TimeSpan.Zero);
        Assert.NotNull(died);
        var registry = new BaseArtifactRegistry(sessions);
        Assert.Null(await registry.TryAcquireMaterializationLockAsync(Model, null, TimeSpan.Zero));

        await using var next = await registry.TryAcquireMaterializationLockAsync(Model, null, TimeSpan.FromSeconds(30));
        Assert.NotNull(next);

        // Letting go late takes nothing from who has it now.
        await died.DisposeAsync();
        Assert.Null(await registry.TryAcquireMaterializationLockAsync(Model, null, TimeSpan.Zero));
    }

    // ===== Cached results =====

    [Theory, InlineData("memory"), InlineData("base")]
    public async Task CachedValues_KeepTheirTypes(string kind)
    {
        var cache = await CacheAsync(kind);
        var outputs = new Dictionary<string, object>
        {
            ["text"] = "a \"b\"\n", ["yes"] = true, ["int"] = 7, ["long"] = 7L, ["whole"] = 2.0, ["double"] = 0.1 + 0.2, ["nan"] = double.NaN,
            ["float"] = 0.1f, ["decimal"] = 1.50m, ["id"] = Guid.NewGuid(), ["when"] = Noon, ["day"] = DateTime.SpecifyKind(new DateTime(2026, 1, 1), DateTimeKind.Utc),
            ["took"] = TimeSpan.FromSeconds(1.5), ["none"] = null!,
            ["floats"] = new[] { 1f, float.NegativeInfinity }, ["names"] = new List<string> { "a", "b" }, ["scores"] = new Dictionary<string, double> { ["auc"] = 1 },
            ["any"] = new List<object> { 1, 2.5, "x", new List<object>() }, ["rows"] = new List<Dictionary<string, object>> { new() { ["n"] = 1.0 } },
            ["nested"] = new Dictionary<string, object> { ["$type"] = "int", ["$value"] = "5", ["deep"] = new object[] { 1L } },
        };
        await cache.SetAsync("f", new CachedNodeResult
        {
            Outputs = outputs, CachedAt = Noon, Duration = TimeSpan.FromSeconds(3), Metadata = new() { ["auc"] = 1.0 }
        });

        var read = await cache.GetAsync("f");

        Assert.Equal((Noon, TimeSpan.FromSeconds(3), 1.0), (read!.CachedAt, read.Duration, read.Metadata!["auc"]));
        Assert.Equal(outputs.Keys, read.Outputs.Keys);
        foreach (var (name, value) in outputs)
        {
            Assert.Equal(value?.GetType(), read.Outputs[name]?.GetType());
            Assert.Equivalent(value, read.Outputs[name], strict: true);
        }
    }

    [Theory, InlineData("memory"), InlineData("base")]
    public async Task CachedResult_ExpiresAndIsDeleted(string kind)
    {
        var cache = await CacheAsync(kind);
        CachedNodeResult Result(TimeSpan? ttl) => new() { Outputs = new() { ["x"] = 1 }, CachedAt = DateTimeOffset.UtcNow.AddHours(-1), Ttl = ttl };
        await cache.SetAsync("old", Result(TimeSpan.FromMinutes(1)));
        await cache.SetAsync("fresh", Result(TimeSpan.FromDays(1)));
        await cache.SetAsync("forever", Result(null));

        Assert.False(await cache.ExistsAsync("old"));
        Assert.Null(await cache.GetAsync("old"));
        Assert.True(await cache.ExistsAsync("fresh"));
        await cache.DeleteAsync("fresh");
        await cache.DeleteAsync("never-there");
        Assert.False(await cache.ExistsAsync("fresh"));
        Assert.True(await cache.ExistsAsync("forever"));
        await cache.ClearAllAsync();
        Assert.False(await cache.ExistsAsync("forever"));
    }

    [Fact]
    public async Task ValueThatCouldNotBeReadBack_IsNotKept_AndTheGraphStillRuns()
    {
        var cache = await CacheAsync("base");
        await Assert.ThrowsAsync<NotSupportedException>(() => cache.SetAsync("f", new CachedNodeResult
        {
            Outputs = new() { ["who"] = DayOfWeek.Monday }, CachedAt = Noon
        }));

        var sessions = await SessionsAsync();
        var made = await Materialize<string>(sessions, new TrainStep(() => new string('x', 20_000_000)));
        Assert.Equal(20_000_000, made.Value.Length);
    }

    // ===== Snapshots =====

    [Theory, InlineData("memory"), InlineData("base")]
    public async Task Snapshots_AreReadNewestFirst_AndPruned(string kind)
    {
        var store = await SnapshotsAsync(kind);
        for (var day = 1; day <= 4; day++)
        {
            await store.SaveSnapshotAsync("g", new GraphSnapshot
            {
                NodeFingerprints = new() { ["train"] = $"f{day}" }, GraphHash = "h", InputHash = "i", Timestamp = Noon.AddDays(day), ExecutionId = $"run{day}",
                PartitionSnapshots = new Dictionary<string, PartitionSnapshot> { ["train"] = new() { Keys = ["mon", "tue"], SnapshotHash = "p" } }
            });
        }

        var latest = await store.GetLatestSnapshotAsync("g");
        Assert.Equal(("run4", "f4", "h", "i", Noon.AddDays(4)), (latest!.ExecutionId, latest.NodeFingerprints["train"], latest.GraphHash, latest.InputHash, latest.Timestamp));
        Assert.Equal(["mon", "tue"], latest.PartitionSnapshots["train"].Keys.Select(key => key.ToString()));
        await store.PruneOldSnapshotsAsync("g", 2);
        Assert.Equal(["run4", "run3"], (await store.ListSnapshotsAsync("g").ToListAsync()).Select(snapshot => snapshot.ExecutionId));
        Assert.Null(await store.GetLatestSnapshotAsync("other"));
    }

    [Fact]
    public async Task BaseSnapshots_DoNotPileUp()
    {
        var store = await SnapshotsAsync("base");
        for (var run = 0; run < BaseGraphSnapshotStore.Kept + 3; run++)
            await store.SaveSnapshotAsync("g", new GraphSnapshot { NodeFingerprints = [], GraphHash = "h", InputHash = "i", Timestamp = Noon.AddDays(run) });

        Assert.Equal(BaseGraphSnapshotStore.Kept, (await store.ListSnapshotsAsync("g").ToListAsync()).Count);
    }

    [Fact]
    public async Task ALargeSnapshot_AndALargeResult_AreKept()
    {
        _hosts.Add(await BaseGraphTestHost.CreateAsync(sqlite: _file));
        var large = new string('x', 15 * 1_048_576);
        var snapshots = await SnapshotsAsync("base");
        for (var run = 1; run <= 3; run++)
            await snapshots.SaveSnapshotAsync("g", new GraphSnapshot { NodeFingerprints = new() { ["n"] = large }, GraphHash = "h", InputHash = "i", Timestamp = Noon.AddDays(run) });
        Assert.Equal(large.Length, (await snapshots.GetLatestSnapshotAsync("g"))!.NodeFingerprints["n"].Length);
        Assert.Equal(3, (await snapshots.ListSnapshotsAsync("g").ToListAsync()).Count);

        var cache = await CacheAsync("base");
        for (var write = 0; write < 2; write++)
            await cache.SetAsync("f", new CachedNodeResult { Outputs = new() { ["model"] = large }, CachedAt = Noon });
        Assert.Equal(large, (await cache.GetAsync("f"))!.Outputs["model"]);
    }

    // ===== All together, on disk =====

    [Fact]
    public async Task AfterARestart_NothingRunsAgain_AndTheScoresAreThere()
    {
        var step = new TrainStep(() => 0.25);

        var before = await Materialize<double>(await Sqlite(), step);
        await _hosts[^1].DisposeAsync();
        var after = await Materialize<double>(await Sqlite(), step);

        Assert.Equal(1, step.Runs);
        Assert.Equal((before.Version, 0.25, before.CreatedAt), (after.Version, after.Value, after.CreatedAt));
        Assert.Equal(0.91, after.Metadata!["auc"]);

        async Task<IBaseSessionFactory> Sqlite()
        {
            _hosts.Add(await BaseGraphTestHost.CreateAsync(sqlite: _file));
            return _hosts[^1].GetRequiredService<IBaseSessionFactory>();
        }
    }

    private static async Task<Artifact<T>> Materialize<T>(IBaseSessionFactory sessions, TrainStep step)
    {
        var services = new ServiceCollection().AddSingleton<IGraphNodeHandler<GraphContext>>(step).BuildServiceProvider();
        var graph = new GraphBuilder().WithId("g").WithName("g")
            .AddHandlerNode("train", "train", "train", node => node.WithProducesArtifact(Model)).Start("train").Build();
        var orchestrator = new GraphOrchestrator<GraphContext>(services, new BaseNodeCacheStore(sessions), new HierarchicalFingerprintCalculator(),
            artifactRegistry: new BaseArtifactRegistry(sessions));
        return await orchestrator.MaterializeAsync<T>(graph, Model);
    }

    private sealed class TrainStep(Func<object> work) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => "train";

        internal int Runs { get; private set; }

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            Runs++;
            return Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(new Dictionary<string, object> { ["model"] = work() },
                TimeSpan.Zero, new NodeExecutionMetadata { CustomMetrics = new Dictionary<string, object> { ["auc"] = 0.91 } }));
        }
    }

    private sealed class StoppedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }
}
