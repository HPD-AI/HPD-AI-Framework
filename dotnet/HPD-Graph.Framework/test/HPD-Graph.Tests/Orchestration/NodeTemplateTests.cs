using FluentAssertions;
using HPD.Graph.Abstractions.Execution;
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

namespace HPD.Graph.Tests.Orchestration;

public class NodeTemplateTests
{
    private sealed class Step(string name, Func<HandlerInputs, Dictionary<string, object>> run) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => name;

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default) =>
            Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(run(inputs), TimeSpan.Zero, new NodeExecutionMetadata()));
    }

    [Fact]
    public async Task ATemplateIsFilledFromEarlierNodes_AndTheGraphsInput_EvenInsideAMap()
    {
        var received = new List<string?>();
        var write = new Step("write", inputs =>
        {
            received.Add(inputs.RenderedTemplate);
            return new() { ["text"] = "done" };
        });
        var services = new ServiceCollection()
            .AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("research", _ => new() { ["summary"] = "facts" }))
            .AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("score", _ => new()
            {
                ["score"] = 7,
                ["tags"] = new List<object> { "a", "b" }
            }))
            .AddSingleton<IGraphNodeHandler<GraphContext>>(write)
            .BuildServiceProvider();
        var each = new GraphBuilder()
            .WithName("each")
            .AddHandlerNode("one", "one", "write", node => node.WithInputTemplate("{{$input.topic}}: {{$input.item}}"))
            .Start("one")
            .Build();
        var graph = new GraphBuilder()
            .WithName("template")
            .AddHandlerNode("research", "research", "research")
            .AddHandlerNode("score", "score", "score")
            .AddHandlerNode("write", "write", "write", node => node.WithInputTemplate(
                "About {{ $input.topic }}: {{research}} | {{score.score}} {{score.tags}} | {{score}} | {literal} {{ not one }}"))
            .AddMapNode("map", each, over: "$nodes.score.tags", maxParallel: 1)
            .Start("research")
            .From("research").To("score").Done()
            .From("score").To("write").Done()
            .From("write").To("map").Done()
            .Build();
        var context = new GraphContext("run", graph, services);
        context.Channels["input:topic"].Set("rain");

        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);

        received.Should().Equal(
            "About rain: facts | 7 [\"a\",\"b\"] | {\"score\":7,\"tags\":[\"a\",\"b\"]} | {literal} {{ not one }}",
            "rain: a",
            "rain: b");
    }

    [Fact]
    public void ATemplateThatReadsAnUnknownOrLaterNodeIsRefused()
    {
        var graph = new GraphBuilder()
            .WithName("bad")
            .AddHandlerNode("research", "research", "research", node => node.WithInputTemplate("{{write}}"))
            .AddHandlerNode("write", "write", "write", node => node.WithInputTemplate("{{reserch}}"))
            .Start("research")
            .From("research").To("write").Done()
            .Build();

        var errors = GraphValidator.Validate(graph).Errors;

        errors.Should().Contain(error => error.Code == "TEMPLATE_NODE_NOT_BEFORE");
        errors.Should().Contain(error => error.Code == "TEMPLATE_UNKNOWN_NODE" && error.Message.Contains("research"));
    }

    [Fact]
    public void ATemplateIsSavedWithTheGraph()
    {
        var config = GraphConfigSerializer.DeserializeConfig(
            """
            graphId: t
            name: t
            start: [a]
            nodes:
              a: { handler: a }
              b: { handler: b, inputTemplate: "Check {{a}}" }
            edges:
              - { from: a, to: b }
            """,
            HpdConfigFormat.Yaml)!;
        var again = GraphConfigSerializer.DeserializeConfig(
            GraphConfigSerializer.SerializeConfig(config, HpdConfigFormat.Json), HpdConfigFormat.Json)!;

        new GraphConfigCompiler().Compile(again).GetNode("b")!.InputTemplate.Should().Be("Check {{a}}");
    }
}
