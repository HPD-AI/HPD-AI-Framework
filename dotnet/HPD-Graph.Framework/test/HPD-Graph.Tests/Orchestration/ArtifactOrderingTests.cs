using System.Collections.Concurrent;
using FluentAssertions;
using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using HPD.Graph.Core.Validation;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Graph.Tests.Orchestration;

/// <summary>A node that requires an artifact runs after the nodes of its graph that produce it.</summary>
public class ArtifactOrderingTests
{
    private readonly ConcurrentQueue<string> _order = new();

    private sealed class Step(string name, ConcurrentQueue<string> order, TimeSpan? delay = null) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => name;

        public async Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            if (delay is { } wait)
                await Task.Delay(wait, cancellationToken);
            order.Enqueue(name);
            return NodeExecutionResult.Success.Single(new Dictionary<string, object> { ["output"] = name }, TimeSpan.Zero, new NodeExecutionMetadata());
        }
    }

    private static readonly ArtifactKey Users = ArtifactKey.FromPath("database", "users");

    // a -> produce (slow), a -> consume; consume requires the artifact produce makes, with no edge between them.
    private static Abstractions.Graph.Graph Graph(ArtifactKey required, IReadOnlyList<string>? space = null) =>
        new GraphBuilder().WithName("artifacts")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("produce", "produce", "produce", node =>
            {
                node.WithProducesArtifact(Users);
                if (space is not null)
                    node.WithArtifactNamespace([.. space]);
            })
            .AddHandlerNode("consume", "consume", "consume", node =>
            {
                node.WithRequiresArtifacts(required);
                if (space is not null)
                    node.WithArtifactNamespace([.. space]);
            })
            .Start("a")
            .From("a").To("produce", "consume").Done()
            .Build();

    private async Task RunAsync(Abstractions.Graph.Graph graph)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("a", _order));
        services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("produce", _order, TimeSpan.FromMilliseconds(150)));
        services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("consume", _order));
        var provider = services.BuildServiceProvider();
        await new GraphOrchestrator<GraphContext>(provider).ExecuteAsync(new GraphContext(Guid.NewGuid().ToString(), graph, provider));
    }

    [Fact]
    public async Task ANodeThatRequiresAnArtifactRunsAfterItsProducer()
    {
        await RunAsync(Graph(Users));

        _order.Should().Equal("a", "produce", "consume");
        ArtifactDependencies.Of(Graph(Users)).Should().ContainSingle()
            .Which.Should().Be(new ArtifactDependencies.Dependency("produce", "consume", Users));
    }

    [Fact]
    public async Task ARequiredKeyIsLookedUpInTheNodesNamespaceFirst()
    {
        await RunAsync(Graph(Users, ["team-a"]));

        _order.Should().Equal("a", "produce", "consume");
    }

    [Fact]
    public async Task AnArtifactNoNodeOfTheGraphProducesOrdersNothing()
    {
        await RunAsync(Graph(ArtifactKey.FromPath("elsewhere")));

        _order.Should().Equal("a", "consume", "produce");
    }

    [Fact]
    public async Task ACycleOfEdgesAndArtifactRequirementsIsAValidationErrorAndDoesNotRun()
    {
        // produce -> consume by an edge, but produce requires what consume makes.
        var graph = new GraphBuilder().WithName("cycle")
            .AddHandlerNode("produce", "produce", "produce", node => node
                .WithProducesArtifact(Users)
                .WithRequiresArtifacts(ArtifactKey.FromPath("reports")))
            .AddHandlerNode("consume", "consume", "consume", node => node.WithProducesArtifact(ArtifactKey.FromPath("reports")))
            .Start("produce")
            .From("produce").To("consume").Done()
            .Build();

        GraphValidator.Validate(graph).Errors.Should().ContainSingle(error => error.Code == "ARTIFACT_DEPENDENCY_CYCLE")
            .Which.Message.Should().Contain("produce -> consume -> produce");
        var run = () => RunAsync(graph);
        (await run.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*cycle*");
        _order.Should().BeEmpty();
    }

    [Fact]
    public void MermaidShowsArtifactDependenciesAsDottedArrows() =>
        Graph(Users).ToMermaid().Should().Contain("produce -.->|database/users| consume");
}
