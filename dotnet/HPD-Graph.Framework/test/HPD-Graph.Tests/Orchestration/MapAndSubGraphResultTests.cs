using FluentAssertions;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using HPD.Graph.Core.Validation;
using HPD.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Graph.Tests.Orchestration;

public class MapAndSubGraphResultTests
{
    private sealed class Step(string name, Func<HandlerInputs, Dictionary<string, object>> run) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => name;

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default) =>
            Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(run(inputs), TimeSpan.Zero, new NodeExecutionMetadata()));
    }

    private static async Task<GraphContext> Run(GraphDefinition graph, params IGraphNodeHandler<GraphContext>[] handlers)
    {
        var services = new ServiceCollection();
        foreach (var handler in handlers)
            services.AddSingleton(handler);
        var provider = services.BuildServiceProvider();
        var context = new GraphContext("run", graph, provider);
        await new GraphOrchestrator<GraphContext>(provider).ExecuteAsync(context);
        return context;
    }

    private static Dictionary<string, object> Output(GraphContext context, string node) =>
        context.Channels[$"node_output:{node}:port:0"].Get<Dictionary<string, object>>()!;

    private static readonly Step List = new("list", _ => new() { ["files"] = new List<object> { "a", "b", "c" }, ["other"] = 1 });

    // The inner node has the same id as the outer one: neither may see the other's outputs.
    private static GraphDefinition Upper() => new GraphBuilder()
        .WithName("upper")
        .AddHandlerNode("list", "list", "upper")
        .Start("list")
        .Build();

    private static readonly Step UpperStep = new("upper", inputs => new() { ["text"] = inputs.Get<string>("item").ToUpperInvariant() });

    [Fact]
    public async Task AMapRunsOverANamedList_AndTheNodeAfterItReadsTheResults()
    {
        IReadOnlyList<object?>? received = null;
        var join = new Step("join", inputs =>
        {
            received = inputs.GetNamespace<object>("each")["results"] as IReadOnlyList<object?>;
            return new() { ["count"] = received!.Count };
        });
        var graph = new GraphBuilder()
            .WithName("map")
            .AddHandlerNode("list", "list", "list")
            .AddMapNode("each", Upper(), over: "files")
            .AddHandlerNode("join", "join", "join")
            .Start("list")
            .From("list").To("each").Done()
            .From("each").To("join").Done()
            .Build();

        var context = await Run(graph, List, UpperStep, join);

        received!.Cast<Dictionary<string, object>>().Select(item => item["text"]).Should().Equal("A", "B", "C");
        Output(context, "join")["count"].Should().Be(3);
    }

    [Fact]
    public async Task ASubGraphReturnsWhatItsOutputNodeProduced()
    {
        var inner = new GraphBuilder()
            .WithName("inner")
            .AddHandlerNode("list", "list", "shout")
            .Start("list")
            .Build();
        var graph = new GraphBuilder()
            .WithName("outer")
            .AddHandlerNode("list", "list", "list")
            .AddSubGraphNode("sub", "sub", inner)
            .Start("list")
            .From("list").To("sub").Done()
            .Build();

        var context = await Run(graph, List, new Step("shout", _ => new() { ["said"] = "hi" }));

        Output(context, "sub").Should().Equal(new Dictionary<string, object> { ["said"] = "hi" });
    }

    [Fact]
    public async Task ASavedMapKeepsWhatItRunsOver()
    {
        var config = GraphConfigSerializer.DeserializeConfig(
            """
            graphId: m
            name: m
            start: [list]
            nodes:
              list: { handler: list }
              each:
                map: { over: $nodes.list.files, each: { handler: upper }, maxParallel: 2 }
            edges:
              - { from: list, to: each }
            """,
            HpdConfigFormat.Yaml)!;

        var again = GraphConfigSerializer.DeserializeConfig(
            GraphConfigSerializer.SerializeConfig(config, HpdConfigFormat.Json), HpdConfigFormat.Json)!;
        var graph = new GraphConfigCompiler().Compile(again);

        var map = graph.GetNode("each")!;
        map.Type.Should().Be(NodeType.Map);
        map.MapOver.Should().Be("$nodes.list.files");
        map.MaxParallelMapTasks.Should().Be(2);
        GraphValidator.Validate(graph).Errors.Should().BeEmpty();
        var context = await Run(graph, List, UpperStep);
        ((List<object?>)Output(context, "each")["results"]).Should().HaveCount(3);
    }

    [Fact]
    public void AMapOverAnUnknownNodeIsRefused()
    {
        var graph = new GraphBuilder()
            .WithName("bad")
            .AddHandlerNode("list", "list", "list")
            .AddMapNode("each", Upper(), over: "$nodes.lsit.files")
            .Start("list")
            .From("list").To("each").Done()
            .Build();

        GraphValidator.Validate(graph).Errors.Should().Contain(error => error.Code == "MAP_UNKNOWN_NODE");
    }

    // ===== A map whose item graph is named by reference =====

    private static GraphDefinition MapByRef(string reference) => new GraphBuilder()
        .WithName("map")
        .AddHandlerNode("list", "list", "list")
        .AddNode("each", "each", NodeType.Map, null, node => node.WithMapRef(reference, over: "files"))
        .Start("list")
        .From("list").To("each").Done()
        .Build();

    private static async Task<GraphContext> RunWithRegistry(GraphDefinition graph, Abstractions.Registry.IGraphRegistry? registry)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IGraphNodeHandler<GraphContext>>(List);
        services.AddSingleton<IGraphNodeHandler<GraphContext>>(UpperStep);
        var provider = services.BuildServiceProvider();
        var context = new GraphContext("run", graph, provider);
        await new GraphOrchestrator<GraphContext>(provider, graphRegistry: registry).ExecuteAsync(context);
        return context;
    }

    [Fact]
    public async Task AMapNamingItsItemGraphByReference_FindsItInTheGraphRegistry()
    {
        var registry = new Core.Registry.InMemoryGraphRegistry();
        registry.RegisterGraph("upper", Upper());

        var context = await RunWithRegistry(MapByRef("upper"), registry);

        ((List<object?>)Output(context, "each")["results"]).Cast<Dictionary<string, object>>()
            .Select(item => item["text"]).Should().Equal("A", "B", "C");
    }

    [Fact]
    public async Task AMapReferenceWithoutARegistryOrToAnUnknownGraph_FailsBeforeAnythingRuns()
    {
        var noRegistry = () => RunWithRegistry(MapByRef("upper"), null);
        (await noRegistry.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*no graph registry*");

        var registry = new Core.Registry.InMemoryGraphRegistry();
        registry.RegisterGraph("other", Upper());
        var unknown = () => RunWithRegistry(MapByRef("upper"), registry);
        (await unknown.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*'upper'*does not have*other*");
    }

    [Fact]
    public async Task AMapReferenceInsideANestedGraph_IsCheckedWhenTheRunStarts()
    {
        var graph = new GraphBuilder().WithName("outer")
            .AddHandlerNode("first", "first", "list")
            .AddSubGraphNode("sub", "sub", MapByRef("missing"))
            .Start("first")
            .From("first").To("sub").Done()
            .Build();
        var ran = false;
        var services = new ServiceCollection();
        services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("list", _ => { ran = true; return new() { ["files"] = new List<object>() }; }));
        var provider = services.BuildServiceProvider();
        var run = () => new GraphOrchestrator<GraphContext>(provider, graphRegistry: new Core.Registry.InMemoryGraphRegistry())
            .ExecuteAsync(new GraphContext("run", graph, provider));

        (await run.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*'missing'*");
        ran.Should().BeFalse("the reference is checked before any node runs");
    }

    [Fact]
    public void AMapReferenceIsAValidationWarning_AndRoundTripsThroughConfig()
    {
        var graph = MapByRef("upper");

        Core.Validation.GraphValidator.Validate(graph).Warnings
            .Should().ContainSingle(warning => warning.Code == "MAP_PROCESSOR_REF_UNCHECKED" && warning.NodeId == "each");
        var json = System.Text.Json.JsonSerializer.Serialize(new Core.Config.GraphConfigExporter().Export(graph),
            Abstractions.Serialization.GraphJsonUtilities.DefaultOptions);
        var reloaded = new Core.Config.GraphConfigCompiler().Compile(
            System.Text.Json.JsonSerializer.Deserialize<Abstractions.Config.GraphConfig>(json, Abstractions.Serialization.GraphJsonUtilities.DefaultOptions)!);
        reloaded.GetNode("each")!.MapProcessorGraphRef.Should().Be("upper");
    }
}
