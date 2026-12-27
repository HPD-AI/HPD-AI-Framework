using System.Collections.Concurrent;
using FluentAssertions;
using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Artifacts;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using HPD.Graph.Core.Registry;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Graph.Tests.Advanced;

/// <summary>
/// A partitioned node's PartitionDependencies: partition P depends on MapInputPartitions(P) of its partitioned
/// producer, for lineage and for what runs when P is materialized or backfilled.
/// </summary>
[Collection("MaterializationTests")]
public class PartitionDependencyTests
{
    private readonly ConcurrentQueue<string> _ran = new();

    /// <summary>Records the partition it runs for and returns it.</summary>
    private sealed class Step(string name, ConcurrentQueue<string> ran) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => name;

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            var partition = context.CurrentPartition?.ToString() ?? "-";
            ran.Enqueue($"{name}:{partition}");
            return Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
                new Dictionary<string, object> { ["output"] = $"{name}@{partition}" }, TimeSpan.Zero, new NodeExecutionMetadata()));
        }
    }

    private static readonly ArtifactKey Daily = ArtifactKey.FromPath("events", "daily");
    private static readonly ArtifactKey Weekly = ArtifactKey.FromPath("events", "weekly");
    private static readonly DateTimeOffset January = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // daily (every day of January) -> weekly (each week depends on its seven days).
    private static Abstractions.Graph.Graph Graph() => new GraphBuilder().WithId("events").WithName("events")
        .AddHandlerNode("daily", "daily", "daily", node => node
            .WithPartitions(TimePartitionDefinition.Daily(January, January.AddMonths(1)))
            .WithProducesArtifact(Daily))
        .AddHandlerNode("weekly", "weekly", "weekly", node => node
            .WithPartitions(TimePartitionDefinition.Weekly(January, January.AddMonths(1)))
            .WithPartitionDependencies(PartitionDependencyMapping.WeeklyFromDaily())
            .WithProducesArtifact(Weekly))
        .Start("daily")
        .From("daily").To("weekly").Done()
        .Build();

    private (GraphOrchestrator<GraphContext> Orchestrator, InMemoryArtifactRegistry Artifacts, IServiceProvider Services) Create()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("daily", _ran));
        services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("weekly", _ran));
        var provider = services.BuildServiceProvider();
        var artifacts = new InMemoryArtifactRegistry();
        var graphs = new InMemoryGraphRegistry();
        graphs.RegisterGraph("events", Graph());
        return (new GraphOrchestrator<GraphContext>(provider, artifactRegistry: artifacts, graphRegistry: graphs), artifacts, provider);
    }

    private IEnumerable<string> Ran(string node) =>
        _ran.Where(entry => entry.StartsWith(node + ":", StringComparison.Ordinal)).Select(entry => entry[(node.Length + 1)..]).Order();

    [Fact]
    public void ThePlanMapsTheMaterializedPartitionToTheProducersPartitions()
    {
        var plan = GraphOrchestrator<GraphContext>.PlanPartitions(Graph(), ["weekly"], "2025-W02");

        plan["weekly"].Keys.Select(key => key.ToString()).Should().Equal("2025-W02");
        plan["weekly"].Mapped.Should().BeFalse();
        plan["daily"].Keys.Select(key => key.ToString()).Should().Equal(
            "2025-01-06", "2025-01-07", "2025-01-08", "2025-01-09", "2025-01-10", "2025-01-11", "2025-01-12");
        plan["daily"].Mapped.Should().BeTrue();
    }

    [Fact]
    public async Task MaterializingAWeek_RunsOnlyItsSevenDays_AndRecordsThemAsItsInputs()
    {
        var (orchestrator, artifacts, _) = Create();

        var week = await orchestrator.MaterializeAsync<string>("events", Weekly, "2025-W02");

        Ran("weekly").Should().Equal("2025-W02");
        Ran("daily").Should().Equal("2025-01-06", "2025-01-07", "2025-01-08", "2025-01-09", "2025-01-10", "2025-01-11", "2025-01-12");
        week.InputVersions.Keys.Select(key => key.ToString()).Order().Should().Equal(
            Enumerable.Range(6, 7).Select(day => $"events/daily@2025-01-{day:D2}"));
        (await artifacts.GetLatestVersionAsync(Daily, "2025-01-06")).Should().NotBeNull();
        (await artifacts.GetLatestVersionAsync(Daily, "2025-01-20")).Should().BeNull("no other day ran");
    }

    [Fact]
    public async Task AMappedPartitionOutsideTheProducersOwnIsNotRun()
    {
        var (orchestrator, _, _) = Create();

        // The first week of 2025 starts on Monday 30 December; the daily partitions start on 1 January.
        await orchestrator.MaterializeAsync<string>("events", Weekly, "2025-W01");

        Ran("daily").Should().Equal("2025-01-01", "2025-01-02", "2025-01-03", "2025-01-04", "2025-01-05");
    }

    [Fact]
    public async Task AFullRunRecordsEachWeeksDaysAsItsInputs()
    {
        var (orchestrator, artifacts, services) = Create();

        await orchestrator.ExecuteAsync(new GraphContext(Guid.NewGuid().ToString(), Graph(), services));

        Ran("daily").Should().HaveCount(31);
        var version = await artifacts.GetLatestVersionAsync(Weekly, "2025-W02");
        var lineage = await artifacts.GetLineageAsync(new ArtifactKey { Path = Weekly.Path, Partition = "2025-W02" }, version!);
        lineage.Keys.Select(key => key.ToString()).Order().Should().Equal(
            Enumerable.Range(6, 7).Select(day => $"events/daily@2025-01-{day:D2}"));
    }

    [Fact]
    public async Task BackfillingWeeksRunsEachWeeksDays()
    {
        var (orchestrator, _, _) = Create();

        await foreach (var _ in orchestrator.BackfillAsync<string>("events", Weekly,
                           [new PartitionKey { Dimensions = ["2025-W02"] }, new PartitionKey { Dimensions = ["2025-W03"] }],
                           new BackfillOptions { MaxParallelPartitions = 1 }))
        {
        }

        Ran("weekly").Should().Equal("2025-W02", "2025-W03");
        Ran("daily").Should().Equal(Enumerable.Range(6, 14).Select(day => $"2025-01-{day:D2}"));
    }
}
