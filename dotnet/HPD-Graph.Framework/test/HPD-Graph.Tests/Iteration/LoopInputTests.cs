using FluentAssertions;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Graph.Tests.Iteration;

public class LoopInputTests
{
    private sealed class Write(List<string?> feedback) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => "write";

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            feedback.Add(inputs.GetNamespace<string>("review").GetValueOrDefault("note"));
            return Done("draft", $"draft {feedback.Count}");
        }
    }

    private sealed class Review : IGraphNodeHandler<GraphContext>
    {
        private int _turns;

        public string HandlerName => "review";

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default) =>
            Done("note", ++_turns < 3 ? $"revise {_turns}" : "approved");
    }

    private static Task<NodeExecutionResult> Done(string key, string value) =>
        Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
            new Dictionary<string, object> { [key] = value }, TimeSpan.Zero, new NodeExecutionMetadata()));

    [Fact]
    public async Task ANodeRunAgainByALoop_ReceivesWhatSentItRound()
    {
        var feedback = new List<string?>();
        var services = new ServiceCollection()
            .AddSingleton<IGraphNodeHandler<GraphContext>>(new Write(feedback))
            .AddSingleton<IGraphNodeHandler<GraphContext>>(new Review())
            .BuildServiceProvider();
        var graph = new GraphBuilder()
            .WithName("loop")
            .AddHandlerNode("write", "write", "write")
            .AddHandlerNode("review", "review", "review")
            .Start("write")
            .Output("write")
            .From("write").To("review").Done()
            .From("review").To("write").WhenContains("note", "revise").Done()
            .Build();
        var context = new GraphContext("run", graph, services);

        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);

        feedback.Should().Equal(null, "revise 1", "revise 2");
    }
}
