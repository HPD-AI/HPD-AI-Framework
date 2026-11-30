using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Abstractions.Storage;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using HPD.Graph.Core.Validation;
using HPD.Graph.Tests.Helpers;
using HPD.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Graph.Tests.Serialization;

public class GraphDocumentTests
{
    private static readonly GraphDocumentOptions Agents = new() { NodeKinds = [new AgentKind()] };

    private const string Document = """
        start: [fetch]
        output: write
        nodes:
          fetch:    { handler: fetch-metrics, with: { days: 7 } }
          research: { agentId: researcher }
          write:    { agentId: writer, thread: floor, timeout: "00:02:00" }
          check:
            graph:
              start: inner
              nodes:
                inner: { agentId: checker }
        edges:
          - { from: fetch, to: research }
          - { from: research, to: write }
          - from: write
            cases:
              - { when: { type: FieldEquals, field: verdict, value: revise }, to: research }
              - { when: { type: IsTrue, field: risky }, to: check }
            default: END
            limit: 3
        """;

    [Fact]
    public void AShortDocumentBecomesAnOrdinaryGraph()
    {
        var config = GraphConfigSerializer.DeserializeConfig(Document, HpdConfigFormat.Yaml, Agents)!;

        config.GraphId.Should().Be("graph");
        config.OutputNodes.Should().Equal("write");
        config.Nodes["fetch"].HandlerName.Should().Be("fetch-metrics");
        config.Nodes["fetch"].Config!.Value.GetProperty("days").GetInt32().Should().Be(7);
        var write = config.Nodes["write"];
        write.Type.Should().Be(NodeKindConfig.Handler);
        write.HandlerName.Should().Be("agent");
        write.Config!.Value.GetProperty("agentId").GetString().Should().Be("writer");
        write.Config!.Value.GetProperty("thread").GetString().Should().Be("floor");
        write.Timeout.Should().Be(TimeSpan.FromMinutes(2));
        config.Nodes["check"].Type.Should().Be(NodeKindConfig.SubGraph);
        config.Nodes["check"].SubGraph!.Nodes["inner"].HandlerName.Should().Be("agent");

        var cases = config.Edges.Where(edge => edge.CaseGroup is not null).ToList();
        cases.Select(edge => edge.To).Should().Equal("research", "check", "END");
        cases.Should().OnlyContain(edge => edge.MaxTraversals == 3);
        config.Edges.Select(edge => $"{edge.From}>{edge.To}").Should().Contain(["START>fetch", "check>END", "write>END"]);

        var graph = new GraphConfigCompiler().Compile(config);
        GraphValidator.Validate(graph).Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HpdConfigFormat.Json)]
    [InlineData(HpdConfigFormat.Yaml)]
    public void WritingWhatWasReadGivesTheSameDocumentAndGraph(HpdConfigFormat format)
    {
        var config = GraphConfigSerializer.DeserializeConfig(Document, HpdConfigFormat.Yaml, Agents)!;

        var written = GraphConfigSerializer.SerializeConfig(config, format, Agents);
        var reread = GraphConfigSerializer.DeserializeConfig(written, format, Agents)!;

        GraphConfigSerializer.SerializeConfig(reread, format, Agents).Should().Be(written);
        AssertSame(reread, config);
        written.Should().Contain("agentId").And.Contain("cases").And.Contain("start")
            .And.NotContain("handlerName").And.NotContain("enableCheckpointing").And.NotContain("START");
    }

    [Fact]
    public void ABuiltGraphSurvivesTheShortForm_IncludingWhatItCannotAbbreviate()
    {
        var config = new GraphBuilder()
            .WithName("built")
            .WithMaxIterations(7)
            .WithSettings(JsonSerializer.SerializeToElement(new { threads = new { floor = "Reuse" } }))
            .AddHandlerNode("a", "First", "work", node => node.WithConfig("n", 1).WithMaxExecutions(2))
            .AddHandlerNode("b", "b", "work")
            .AddHandlerNode("c", "c", "work")
            .Start("a")
            .Output("c")
            .From("a").To("b").WhenIn("kind", "x", "y")
            .From("a").To("c").Otherwise()
            .From("b").To("c").WhenCustom("ready", 3)
            .From("c").To("a").WhenTrue("again")
            .Done()
            .ToConfig();

        var written = GraphConfigSerializer.SerializeConfig(config, HpdConfigFormat.Yaml);
        var reread = GraphConfigSerializer.DeserializeConfig(written, HpdConfigFormat.Yaml)!;

        AssertSame(reread, config);
    }

    [Fact]
    public void WhateverHoldsAGraphWritesItTheSameWay()
    {
        var config = GraphConfigSerializer.DeserializeConfig(Document, HpdConfigFormat.Yaml, Agents)! with
        {
            Config = JsonSerializer.SerializeToElement(new { threads = new[] { "floor" } })
        };
        var stored = new StoredGraph { GraphId = "report", Name = "report", GraphVersion = "1", Config = config };

        var json = GraphConfigSerializer.SerializeStoredGraph(stored);
        var plain = JsonSerializer.Serialize(config, GraphJsonUtilities.DefaultOptions);

        foreach (var written in new[] { json, plain })
        {
            written.Should().Contain("\"start\"").And.NotContain("handlerName").And.NotContain("enableCheckpointing");
        }
        AssertSame(GraphConfigSerializer.DeserializeStoredGraph(json)!.Config, config);
        AssertSame(JsonSerializer.Deserialize<GraphConfig>(plain, GraphJsonUtilities.DefaultOptions)!, config);
    }

    [Fact]
    public void ASettingLeftOutLoadsAsItsDefault()
    {
        var config = JsonSerializer.Deserialize<GraphConfig>(
            """{ "nodes": { "a": { "handler": "h" } }, "edges": [] }""", GraphJsonUtilities.DefaultOptions)!;

        config.MaxIterations.Should().Be(new GraphConfig { GraphId = "g", Name = "g" }.MaxIterations);
        config.EntryNodeId.Should().Be("START");
        config.Nodes["a"].EnableCheckpointing.Should().BeTrue();
        config.Nodes["a"].OutputPortCount.Should().Be(1);
    }

    [Fact]
    public void TheProcessorGraphsOfAMapTakeTheSameForm()
    {
        var config = GraphConfigSerializer.DeserializeConfig("""
            start: each
            nodes:
              each:
                type: Map
                mapProcessorGraph:
                  start: one
                  nodes: { one: { handler: h } }
            """, HpdConfigFormat.Yaml)!;

        config.Nodes["each"].MapProcessorGraph!.Nodes["one"].HandlerName.Should().Be("h");
        var written = GraphConfigSerializer.SerializeConfig(config, HpdConfigFormat.Yaml);
        written.Should().Contain("mapProcessorGraph").And.NotContain("handlerName");
        AssertSame(GraphConfigSerializer.DeserializeConfig(written, HpdConfigFormat.Yaml)!, config);
    }

    [Theory]
    [InlineData("{ nodes: { a: { } } }", "does not say what it runs")]
    [InlineData("{ nodes: { a: { agentId: x, handler: y } } }", "takes no handler")]
    [InlineData("{ nodes: { a: { id: b, handler: y } } }", "another id")]
    [InlineData("{ nodes: { a: { handlerName: z } } }", "says 'handler'")]
    [InlineData("{ nodes: { a: { handler: y, config: {} } } }", "says 'with'")]
    [InlineData("{ nodes: { a: { handler: y } }, edges: [ { from: a, to: a, condition: { type: Always } } ] }", "says 'when'")]
    [InlineData("{ nodes: { a: { handler: y } }, edges: [ { from: a, to: a, maxTraversals: 2 } ] }", "says 'limit'")]
    [InlineData("{ nodes: { a: { handler: y, tiemout: 1 } } }", "tiemout")]
    [InlineData("{ nodes: { a: { handler: y } }, edges: [ { from: a, default: a } ] }", "default but no cases")]
    [InlineData("{ nodes: { a: { handler: y } }, edges: [ { from: a, cases: [] } ] }", "at least one case")]
    [InlineData("{ nodes: { a: { handler: y } }, edges: [ { from: a, to: a, cases: [ { to: a, when: { type: Always } } ] } ] }", "inside them")]
    [InlineData("{ start: 5, nodes: { a: { handler: y } } }", "node id or a list")]
    [InlineData("[", "YAML")]
    public void MistakesAreNamed(string yaml, string expected)
    {
        var act = () => GraphConfigSerializer.DeserializeConfig(yaml, HpdConfigFormat.Yaml, Agents);

        act.Should().Throw<JsonException>().WithMessage($"*{expected}*");
    }

    [Fact]
    public void NamesThatPointAtNothingAreRefused_WithASuggestion()
    {
        var config = GraphConfigSerializer.DeserializeConfig("""
            start: write
            output: writ
            nodes: { write: { handler: h }, review: { handler: h } }
            edges:
              - { from: write, to: review, when: { type: FieldExists, field: $nodes.wrte.text } }
              - { from: review, to: END, when: { type: FieldExists, field: $nodes.write } }
            """, HpdConfigFormat.Yaml)!;

        var errors = GraphValidator.Validate(new GraphConfigCompiler().Compile(config)).Errors;

        errors.Should().Contain(error => error.Code == "UNKNOWN_OUTPUT_NODE" && error.Message.Contains("'write'"));
        errors.Should().Contain(error => error.Code == "CONDITION_UNKNOWN_NODE" && error.Message.Contains("'write'"));
        errors.Should().Contain(error => error.Code == "CONDITION_BAD_PATH");
    }

    [Fact]
    public async Task AGraphBuiltWithStartAndOutputRuns()
    {
        var services = TestServiceProvider.Create(s => s.AddSingleton<IGraphNodeHandler<GraphContext>>(new SuccessHandler()));
        var graph = new GraphBuilder()
            .WithName("run")
            .AddHandlerNode("a", "a", "SuccessHandler")
            .AddHandlerNode("b", "b", "SuccessHandler")
            .Start("a")
            .Output("b")
            .From("a").To("b")
            .Done()
            .Build();
        var context = new GraphContext("run", graph, services);

        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);

        graph.OutputNodes.Should().Equal("b");
        context.CompletedNodes.Should().Contain(["a", "b"]);
        graph.Edges.Select(edge => $"{edge.From}>{edge.To}").Should().BeEquivalentTo("a>b", "START>a", "b>END");
    }

    // The long forms, with edge order ignored: the short form does not promise it.
    private static void AssertSame(GraphConfig actual, GraphConfig expected)
    {
        static string Canonical(GraphConfig config) => GraphConfigSerializer.SerializeConfig(config with
        {
            Edges = config.Edges.OrderBy(edge => edge.From).ThenBy(edge => edge.To).ThenBy(edge => edge.Priority).ToList()
        });
        var left = JsonNode.Parse(Canonical(actual));
        var right = JsonNode.Parse(Canonical(expected));
        JsonNode.DeepEquals(left, right).Should().BeTrue("{0}\nshould equal\n{1}", left!.ToJsonString(), right!.ToJsonString());
    }

    private sealed class AgentKind : IGraphNodeKind
    {
        public string HandlerName => "agent";

        public IReadOnlyList<string> Keys => ["agentId", "agent", "agentFile", "thread", "retention", "approval"];
    }
}
