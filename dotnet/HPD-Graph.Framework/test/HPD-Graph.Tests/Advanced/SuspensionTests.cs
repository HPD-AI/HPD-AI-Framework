using FluentAssertions;
using HPD.Graph.Abstractions.Checkpointing;
using HPD.Graph.Core.Checkpointing;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using HPD.Graph.Tests.Helpers;
using Xunit;

namespace HPD.Graph.Tests.Advanced;

/// <summary>A node that waits on something outside the graph saves where the run got to and stops it.</summary>
public class SuspensionTests
{
    private static (GraphContext Context, IServiceProvider Services) Suspending()
    {
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("suspender", "SuspendingHandler")
            .AddEndNode()
            .AddEdge("start", "suspender")
            .AddEdge("suspender", "end")
            .Build();
        var services = TestServiceProvider.Create();
        return (new GraphContext("test-exec", graph, services), services);
    }

    [Fact]
    public async Task WithACheckpointStore_TheRunIsSaved()
    {
        var store = new InMemoryCheckpointStore();
        var (context, services) = Suspending();

        await Assert.ThrowsAsync<GraphSuspendedException>(
            () => new GraphOrchestrator<GraphContext>(services, checkpointStore: store).ExecuteAsync(context));

        (await store.ListCheckpointsAsync("test-exec")).Should().NotBeEmpty();
        context.CompletedNodes.Should().NotContain("suspender");
    }

    [Fact]
    public async Task WithoutOne_TheRunStillStops()
    {
        var (context, services) = Suspending();

        await Assert.ThrowsAsync<GraphSuspendedException>(
            () => new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context));
    }

    [Fact]
    public async Task ASuspensionThatCannotBeSavedFailsTheRun()
    {
        var (context, services) = Suspending();

        var error = await Assert.ThrowsAnyAsync<Exception>(() =>
            new GraphOrchestrator<GraphContext>(services, checkpointStore: new FailingStore()).ExecuteAsync(context));

        error.Should().NotBeOfType<GraphSuspendedException>();
        error.Message.Should().Contain("disk full");
    }

    private sealed class FailingStore : IGraphCheckpointBuffer
    {
        public CheckpointRetentionMode RetentionMode => CheckpointRetentionMode.LatestOnly;

        public Task SaveCheckpointAsync(GraphCheckpoint checkpoint, CancellationToken ct = default) =>
            throw new IOException("disk full");

        public Task<GraphCheckpoint?> LoadLatestCheckpointAsync(string executionId, CancellationToken ct = default) =>
            Task.FromResult<GraphCheckpoint?>(null);

        public Task<GraphCheckpoint?> LoadCheckpointAsync(string checkpointId, CancellationToken ct = default) =>
            Task.FromResult<GraphCheckpoint?>(null);

        public Task DeleteCheckpointsAsync(string executionId, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<GraphCheckpoint>> ListCheckpointsAsync(
            string executionId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GraphCheckpoint>>([]);
    }
}
