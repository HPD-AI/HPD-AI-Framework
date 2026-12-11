using FluentAssertions;
using HPD.Graph.Abstractions.Graph;
using Xunit;

namespace HPD.Graph.Tests.Journal;

/// <summary>Node versions, which a resumed execution checks against the versions its journal recorded.</summary>
public class NodeVersioningTests
{
    #region Node Version Tests

    [Fact]
    public void Node_DefaultVersion_ShouldBe1_0()
    {
        // Arrange & Act
        var node = new Node
        {
            Id = "test",
            Name = "Test Node",
            Type = NodeType.Handler,
            HandlerName = "TestHandler"
        };

        // Assert
        node.Version.Should().Be("1.0");
    }

    [Fact]
    public void Node_CustomVersion_ShouldBeSet()
    {
        // Arrange & Act
        var node = new Node
        {
            Id = "test",
            Name = "Test Node",
            Type = NodeType.Handler,
            HandlerName = "TestHandler",
            Version = "2.5"
        };

        // Assert
        node.Version.Should().Be("2.5");
    }

    [Fact]
    public void Node_VersionCanBeUpdated()
    {
        // Arrange
        var nodeV1 = new Node
        {
            Id = "test",
            Name = "Test Node",
            Type = NodeType.Handler,
            HandlerName = "TestHandler",
            Version = "1.0"
        };

        // Act
        var nodeV2 = nodeV1 with { Version = "2.0" };

        // Assert
        nodeV1.Version.Should().Be("1.0");
        nodeV2.Version.Should().Be("2.0");
        nodeV2.Id.Should().Be(nodeV1.Id); // Other properties preserved
    }

    #endregion
}
