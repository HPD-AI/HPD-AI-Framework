using FluentAssertions;
using HPD.Graph.Abstractions.Checkpointing;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Checkpointing;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Graph.Tests.Checkpointing;

/// <summary>A run stopped part way carries on from its saved, serialized, checkpoint.</summary>
public class ResumeStateTests
{
    // Keeps only the serialized form, as a durable store does.
    private sealed class SerializedStore : IGraphCheckpointBuffer
    {
        private string? _latest;

        public CheckpointRetentionMode RetentionMode => CheckpointRetentionMode.LatestOnly;

        public Task SaveCheckpointAsync(GraphCheckpoint checkpoint, CancellationToken ct = default)
        {
            _latest = GraphCheckpointCodec.Serialize(checkpoint);
            return Task.CompletedTask;
        }

        public Task<GraphCheckpoint?> LoadLatestCheckpointAsync(string executionId, CancellationToken ct = default) =>
            Task.FromResult(_latest is null ? null : GraphCheckpointCodec.Deserialize(_latest));

        public Task<GraphCheckpoint?> LoadCheckpointAsync(string checkpointId, CancellationToken ct = default) =>
            LoadLatestCheckpointAsync(checkpointId, ct);

        public Task DeleteCheckpointsAsync(string executionId, CancellationToken ct = default) => Task.CompletedTask;

        public async Task<IReadOnlyList<GraphCheckpoint>> ListCheckpointsAsync(string executionId, CancellationToken ct = default) =>
            await LoadLatestCheckpointAsync(executionId, ct) is { } latest ? [latest] : [];
    }

    private sealed class Step(string name, Func<int, string> answer, List<string> ran) : IGraphNodeHandler<GraphContext>
    {
        private int _calls;

        public string HandlerName => name;

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            var text = answer(++_calls);
            lock (ran) ran.Add(name);
            return Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
                new Dictionary<string, object> { ["text"] = text }, TimeSpan.Zero, new NodeExecutionMetadata()));
        }
    }

    private sealed class Approver(Func<int, bool> answer) : INodeApprover
    {
        public int Asked { get; private set; }

        public Task<NodeApprovalDecision> RequestAsync(NodeApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new NodeApprovalDecision(answer(++Asked)));
    }

    // Stands for the process dying.
    private static string Stop() => throw new OperationCanceledException("stopped");

    private readonly List<string> _ran = [];
    private readonly SerializedStore _store = new();

    private IServiceProvider Services(INodeApprover? approver, params (string Name, Func<int, string> Answer)[] steps)
    {
        var services = new ServiceCollection();
        foreach (var (name, answer) in steps)
            services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step(name, answer, _ran));
        if (approver is not null)
            services.AddSingleton(approver);
        return services.BuildServiceProvider();
    }

    private async Task<GraphContext> Run(GraphDefinition graph, IServiceProvider services, bool resume)
    {
        var context = new GraphContext("run", graph, services);
        var orchestrator = new GraphOrchestrator<GraphContext>(services, checkpointStore: _store);
        await (resume ? orchestrator.ResumeAsync(context) : orchestrator.ExecuteAsync(context));
        return context;
    }

    [Fact]
    public async Task ASkippedBranchStaysSkipped()
    {
        var graph = new GraphBuilder().WithName("skip")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("no", "no", "no")
            .AddHandlerNode("yes", "yes", "yes")
            .AddHandlerNode("last", "last", "last")
            .Start("a")
            .Output("last")
            .From("a").To("no").WhenEquals("text", "other").Done()
            .From("a").To("yes").WhenEquals("text", "go").Done()
            .From("yes").To("last").Done()
            .Build();
        var services = Services(null,
            ("a", _ => "go"), ("no", _ => "no"), ("yes", _ => "yes"),
            ("last", call => call == 1 ? Stop() : "done"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(graph, services, resume: false));
        await Run(graph, services, resume: true);

        _ran.Should().Equal("a", "yes", "last");
    }

    [Theory]
    [InlineData(2, 99)]
    [InlineData(99, 2)]
    public async Task ALoopCarriesOnFromThePassItWasOn(int writeStopsAt, int checkStopsAt)
    {
        var graph = new GraphBuilder().WithName("loop")
            .AddHandlerNode("write", "write", "write")
            .AddHandlerNode("check", "check", "check")
            .Start("write")
            .Output("write")
            .From("write").To("check").Done()
            // A loop edge is taken only when its source's output changed, so each verdict says which pass it is.
            .From("check").To("write").WhenContains("text", "again").Done()
            .Build();
        var drafts = 0;
        var passes = 0;
        var services = Services(null,
            ("write", call => call == writeStopsAt ? Stop() : $"draft {++drafts}"),
            ("check", call => call == checkStopsAt ? Stop() : ++passes < 3 ? $"again {passes}" : "good"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(graph, services, resume: false));
        await Run(graph, services, resume: true);

        _ran.Should().Equal("write", "check", "write", "check", "write", "check");
    }

    [Fact]
    public async Task AWaitingApprovalIsAskedAgain_WithoutRunningTheNodeAgain_AndAnAnswerIsKept()
    {
        var graph = new GraphBuilder().WithName("approval")
            .AddHandlerNode("draft", "draft", "draft", node => node.RequiresApproval())
            .AddHandlerNode("publish", "publish", "publish")
            .Start("draft")
            .From("draft").To("publish").Done()
            .Build();
        var approver = new Approver(asked => asked == 1 ? Stop() == "" : true);
        var services = Services(approver,
            ("draft", _ => "draft"), ("publish", call => call == 1 ? Stop() : "published"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(graph, services, resume: false));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(graph, services, resume: true));
        var context = await Run(graph, services, resume: true);

        _ran.Should().Equal("draft", "publish");
        approver.Asked.Should().Be(2);
        context.CompletedNodes.Should().Contain("publish");
    }
}
