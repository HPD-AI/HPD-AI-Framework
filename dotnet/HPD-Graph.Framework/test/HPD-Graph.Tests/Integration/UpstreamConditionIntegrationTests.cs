using HPD.Graph.Abstractions.Expressions;
using FluentAssertions;
using HPD.Graph.Tests.Helpers;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;

namespace HPD.Graph.Tests.Integration;

/// <summary>
/// Integration tests for upstream condition patterns using GraphBuilder fluent API.
/// Tests the convenience methods RequireOneSuccess, RequireAllDone, RequirePartialSuccess.
/// </summary>
public class UpstreamConditionIntegrationTests
{
    private readonly IServiceProvider _services;

    public UpstreamConditionIntegrationTests()
    {
        _services = TestServiceProvider.Create();
    }

    // ========================================
    // GraphBuilder Fluent API Tests
    // ========================================

    [Fact]
    public void RequireOneSuccess_SetsCorrectConditionOnAllIncomingEdges()
    {
        // Arrange & Act
        var graph = new GraphBuilder()
            .WithName("TestGraph")
            .AddNode("start", "Start", NodeType.Start)
            .AddNode("upstream1", "Upstream 1", NodeType.Handler, "SuccessHandler")
            .AddNode("upstream2", "Upstream 2", NodeType.Handler, "FailureHandler")
            .AddNode("target", "Target", NodeType.Handler, "SuccessHandler")
            .AddNode("end", "End", NodeType.End)
            .AddEdge("start", "upstream1")
            .AddEdge("start", "upstream2")
            .AddEdge("upstream1", "target")
            .AddEdge("upstream2", "target")
            .RequireOneSuccess("target") // Apply condition
            .AddEdge("target", "end")
            .Build();

        // Assert
        var targetEdges = graph.Edges.Where(e => e.To == "target").ToList();
        targetEdges.Should().HaveCount(2, "target has two incoming edges");

        foreach (var edge in targetEdges)
        {
            edge.Upstream.Should().Be(UpstreamRule.OneSuccess,
                $"edge {edge.From} → {edge.To} should have UpstreamOneSuccess condition");
        }
    }

    [Fact]
    public void RequireAllDone_SetsCorrectConditionOnAllIncomingEdges()
    {
        // Arrange & Act
        var graph = new GraphBuilder()
            .WithName("TestGraph")
            .AddNode("start", "Start", NodeType.Start)
            .AddNode("scraper1", "Scraper 1", NodeType.Handler, "SuccessHandler")
            .AddNode("scraper2", "Scraper 2", NodeType.Handler, "FailureHandler")
            .AddNode("aggregate", "Aggregate", NodeType.Handler, "SuccessHandler")
            .AddNode("end", "End", NodeType.End)
            .AddEdge("start", "scraper1")
            .AddEdge("start", "scraper2")
            .AddEdge("scraper1", "aggregate")
            .AddEdge("scraper2", "aggregate")
            .RequireAllDone("aggregate")
            .AddEdge("aggregate", "end")
            .Build();

        // Assert
        var aggregateEdges = graph.Edges.Where(e => e.To == "aggregate").ToList();
        aggregateEdges.Should().HaveCount(2);

        foreach (var edge in aggregateEdges)
        {
            edge.Upstream.Should().Be(UpstreamRule.AllDone);
        }
    }

    [Fact]
    public void RequirePartialSuccess_SetsCorrectConditionOnAllIncomingEdges()
    {
        // Arrange & Act
        var graph = new GraphBuilder()
            .WithName("TestGraph")
            .AddNode("start", "Start", NodeType.Start)
            .AddNode("validator1", "Validator 1", NodeType.Handler, "SuccessHandler")
            .AddNode("validator2", "Validator 2", NodeType.Handler, "FailureHandler")
            .AddNode("finalize", "Finalize", NodeType.Handler, "SuccessHandler")
            .AddNode("end", "End", NodeType.End)
            .AddEdge("start", "validator1")
            .AddEdge("start", "validator2")
            .AddEdge("validator1", "finalize")
            .AddEdge("validator2", "finalize")
            .RequirePartialSuccess("finalize")
            .AddEdge("finalize", "end")
            .Build();

        // Assert
        var finalizeEdges = graph.Edges.Where(e => e.To == "finalize").ToList();
        finalizeEdges.Should().HaveCount(2);

        foreach (var edge in finalizeEdges)
        {
            edge.Upstream.Should().Be(UpstreamRule.AllDoneOneSuccess);
        }
    }

    [Fact]
    public void WithUpstream_NoIncomingEdges_ThrowsException()
    {
        // Arrange & Act
        var act = () => new GraphBuilder()
            .WithName("TestGraph")
            .AddNode("start", "Start", NodeType.Start)
            .AddNode("orphan", "Orphan", NodeType.Handler, "SuccessHandler")
            .AddNode("end", "End", NodeType.End)
            .WithUpstream("orphan", UpstreamRule.OneSuccess) // No incoming edges!
            .Build();

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*has no incoming edges*");
    }

    // Formerly an upstream rule replaced the edge's condition, so an edge with a condition refused one. Now an edge has
    // both, and both must hold.
    [Fact]
    public void WithUpstream_KeepsTheEdgesCondition()
    {
        var graph = new GraphBuilder()
            .WithName("TestGraph")
            .AddNode("start", "Start", NodeType.Start)
            .AddNode("upstream", "Upstream", NodeType.Handler, "SuccessHandler")
            .AddNode("target", "Target", NodeType.Handler, "SuccessHandler")
            .AddNode("end", "End", NodeType.End)
            .AddEdge("start", "upstream")
            .AddEdge("upstream", "target", edge => edge.When(Expr.Op("exists", Expr.P("test"))))
            .WithUpstream("target", UpstreamRule.OneSuccess)
            .Build();

        var edge = graph.Edges.Single(edge => edge.To == "target");
        edge.When.Should().Be(Expr.Op("exists", Expr.P("test")));
        edge.Upstream.Should().Be(UpstreamRule.OneSuccess);
        edge.DescribeCondition().Should().Be("upstream OneSuccess and exists(test)");
    }

    [Fact]
    public void WithUpstream_OnADefaultEdge_ThrowsException()
    {
        // Arrange & Act
        var act = () => new GraphBuilder()
            .WithName("TestGraph")
            .AddNode("start", "Start", NodeType.Start)
            .AddNode("upstream", "Upstream", NodeType.Handler, "SuccessHandler")
            .AddNode("target", "Target", NodeType.Handler, "SuccessHandler")
            .AddNode("end", "End", NodeType.End)
            .AddEdge("start", "upstream")
            .AddEdge("upstream", "target", edge => edge.AsDefault())
            .WithUpstream("target", UpstreamRule.OneSuccess)
            .Build();

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*is a default edge*");
    }

    // ========================================
    // Expression Description Tests
    // ========================================

    [Fact]
    public void EdgeCondition_UpstreamOneSuccess_HasCorrectDescription()
    {
        // Arrange
        var edge = new Edge { From = "a", To = "b", Upstream = UpstreamRule.OneSuccess };

        // Act
        var description = edge.DescribeCondition();

        // Assert
        description.Should().Be("upstream OneSuccess");
    }

    [Fact]
    public void EdgeCondition_UpstreamAllDone_HasCorrectDescription()
    {
        // Arrange
        var edge = new Edge { From = "a", To = "b", Upstream = UpstreamRule.AllDone };

        // Act
        var description = edge.DescribeCondition();

        // Assert
        description.Should().Be("upstream AllDone");
    }
}
