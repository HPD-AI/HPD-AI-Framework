using FluentAssertions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using HPD.Graph.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Graph.Tests.Routing;

public class DefaultEdgeRoutingTests
{
    [Fact]
    public async Task ADefaultEdgeIsNotFollowedWhenAnotherEdgeFromTheNodeMatched()
    {
        var services = TestServiceProvider.Create(s => s.AddSingleton<IGraphNodeHandler<GraphContext>>(new SuccessHandler()));
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("source", "SuccessHandler")
            .AddHandlerNode("matched", "SuccessHandler")
            .AddHandlerNode("fallback", "SuccessHandler")
            .AddEndNode()
            .AddEdge("start", "source")
            .AddEdge("source", "matched", new EdgeCondition
            {
                Type = ConditionType.FieldEquals,
                Field = "output",
                Value = "success"
            })
            .AddEdge("source", "fallback", new EdgeCondition { Type = ConditionType.Default })
            .AddEdge("matched", "end")
            .AddEdge("fallback", "end")
            .Build();
        var context = new GraphContext("default-edge", graph, services);

        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);

        context.CompletedNodes.Should().Contain("matched");
        context.GetNodeExecutionCount("fallback").Should().Be(0);
    }
}
