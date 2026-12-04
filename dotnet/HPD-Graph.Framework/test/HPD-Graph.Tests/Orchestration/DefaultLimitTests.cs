using FluentAssertions;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using HPD.Graph.Core.Validation;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Graph.Tests.Orchestration;

/// <summary>The framework sets no limit of its own, and refuses one that allows nothing.</summary>
public class DefaultLimitTests
{
    private sealed class Count : IGraphNodeHandler<GraphContext>
    {
        public int Calls;

        public string HandlerName => "count";

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref Calls);
            return Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
                new Dictionary<string, object> { ["text"] = call < 60 ? $"again {call}" : "done" },
                TimeSpan.Zero, new NodeExecutionMetadata()));
        }
    }

    private static GraphBuilder Loop() => new GraphBuilder().WithName("loop")
        .AddHandlerNode("a", "a", "count")
        .AddHandlerNode("b", "b", "echo")
        .Start("a")
        .Output("a")
        .From("a").To("b").Done()
        .From("b").To("a").WhenContains("text", "again").Done();

    private sealed class Echo(Count source) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => "echo";

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default) =>
            Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
                new Dictionary<string, object> { ["text"] = source.Calls < 60 ? $"again {source.Calls}" : "done" },
                TimeSpan.Zero, new NodeExecutionMetadata()));
    }

    private static async Task<int> Run(HPD.Graph.Abstractions.Graph.Graph graph)
    {
        var count = new Count();
        var services = new ServiceCollection()
            .AddSingleton<IGraphNodeHandler<GraphContext>>(count)
            .AddSingleton<IGraphNodeHandler<GraphContext>>(new Echo(count))
            .BuildServiceProvider();
        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(new GraphContext("run", graph, services));
        return count.Calls;
    }

    [Fact]
    public async Task ALoopRunsAsOftenAsItsConditionSays() => (await Run(Loop().Build())).Should().Be(60);

    [Fact]
    public async Task ASetLimitStopsIt() => (await Run(Loop().WithMaxIterations(3).Build())).Should().Be(3);

    [Fact]
    public void ALimitThatAllowsNothingIsRefused()
    {
        var builder = () => Loop().WithMaxIterations(0);
        builder.Should().Throw<ArgumentOutOfRangeException>();

        var graph = Loop().Build() with { MaxIterations = -1, ExecutionTimeout = TimeSpan.Zero };
        GraphValidator.Validate(graph).Errors.Count(error => error.Code == "INVALID_LIMIT").Should().Be(2);
    }
}
