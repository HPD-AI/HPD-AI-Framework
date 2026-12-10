using System.Text.Json;
using FluentAssertions;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using HPD.Graph.Core.Validation;
using HPD.Graph.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Graph.Tests.Routing;

public class ConditionRulesTests
{
    private static readonly Dictionary<string, object> Outputs = new()
    {
        ["text"] = "Ready",
        ["number"] = 5,
        ["flag"] = true,
        ["nothing"] = null!,
        ["tags"] = new[] { "a", "b" },
        ["empty"] = Array.Empty<string>(),
        ["risk"] = new Dictionary<string, object> { ["level"] = "high" },
        ["json"] = JsonSerializer.SerializeToElement(new { score = 7 }),
        ["dotted.key"] = "literal"
    };

    private static bool Holds(ConditionType type, string? field, object? value = null, bool ignoreCase = false) =>
        ConditionEvaluator.Evaluate(
            new EdgeCondition { Type = type, Field = field, Value = value, IgnoreCase = ignoreCase }, Outputs, null, null);

    [Theory]
    [InlineData(ConditionType.FieldEquals)]
    [InlineData(ConditionType.FieldNotEquals)]
    [InlineData(ConditionType.FieldGreaterThan)]
    [InlineData(ConditionType.FieldLessThanOrEqual)]
    [InlineData(ConditionType.FieldContains)]
    [InlineData(ConditionType.FieldStartsWith)]
    [InlineData(ConditionType.FieldIsEmpty)]
    [InlineData(ConditionType.FieldIsNotEmpty)]
    [InlineData(ConditionType.In)]
    [InlineData(ConditionType.NotIn)]
    [InlineData(ConditionType.IsTrue)]
    [InlineData(ConditionType.IsFalse)]
    [InlineData(ConditionType.FieldExists)]
    public void AMissingFieldFailsEveryComparison_IncludingTheNegativeOnes(ConditionType type) =>
        Holds(type, "absent", new[] { "x" }).Should().BeFalse();

    [Fact]
    public void OnlyNotExistsHoldsForAMissingField_AndNotNegatesWhatItWraps()
    {
        Holds(ConditionType.FieldNotExists, "absent").Should().BeTrue();
        ConditionEvaluator.Evaluate(
            new EdgeCondition
            {
                Type = ConditionType.Not,
                Conditions = [new EdgeCondition { Type = ConditionType.FieldEquals, Field = "absent", Value = "x" }]
            },
            Outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void TextIsCaseSensitiveUnlessAskedOtherwise()
    {
        foreach (var type in new[] { ConditionType.FieldEquals, ConditionType.FieldContains, ConditionType.FieldStartsWith })
        {
            Holds(type, "text", "ready").Should().BeFalse(type.ToString());
            Holds(type, "text", "ready", ignoreCase: true).Should().BeTrue(type.ToString());
        }
        Holds(ConditionType.In, "text", new[] { "READY" }, ignoreCase: true).Should().BeTrue();
        Holds(ConditionType.FieldMatchesRegex, "text", "^rea", ignoreCase: true).Should().BeTrue();
    }

    [Fact]
    public void ValuesOfDifferentKindsAreNeitherEqualNorOrdered()
    {
        Holds(ConditionType.FieldEquals, "number", "5").Should().BeFalse();
        Holds(ConditionType.FieldNotEquals, "number", "5").Should().BeFalse();
        Holds(ConditionType.FieldGreaterThan, "number", "1").Should().BeFalse();
        Holds(ConditionType.FieldEquals, "flag", "True").Should().BeFalse();
        // Numbers compare by value whatever their type.
        Holds(ConditionType.FieldEquals, "number", 5L).Should().BeTrue();
        Holds(ConditionType.FieldNotEquals, "number", 6.0).Should().BeTrue();
        // Null is comparable with anything.
        Holds(ConditionType.FieldNotEquals, "nothing", "x").Should().BeTrue();
        Holds(ConditionType.FieldEquals, "nothing").Should().BeTrue();
    }

    [Fact]
    public void ContainsAnyAndAllTakeASingleValueAsAListOfOne()
    {
        Holds(ConditionType.FieldContainsAll, "tags", "a").Should().BeTrue();
        Holds(ConditionType.FieldContainsAll, "tags", "zzz").Should().BeFalse();
        Holds(ConditionType.FieldContainsAny, "tags", "a").Should().BeTrue();
        Holds(ConditionType.FieldContainsAny, "tags", "zzz").Should().BeFalse();
        Holds(ConditionType.FieldContainsAny, "text", JsonSerializer.SerializeToElement("Ready")).Should().BeTrue();
    }

    [Theory]
    [InlineData(9007199254740993L, 9007199254740992L, 1)]
    [InlineData(long.MaxValue, long.MaxValue - 1, 1)]
    [InlineData(9007199254740993L, 9007199254740992d, 1)]
    [InlineData(9007199254740992d, 9007199254740993L, -1)]
    [InlineData(9007199254740992L, 9007199254740992d, 0)]
    [InlineData(ulong.MaxValue, 18446744073709551614UL, 1)]
    [InlineData(5, 5.0, 0)]
    [InlineData(5, 5.5, -1)]
    [InlineData(0.1, 0.1, 0)]
    [InlineData(1e300, 5, 1)]
    public void NumbersCompareWithoutLosingPrecision(object field, object value, int order)
    {
        foreach (var actual in new[] { field, JsonSerializer.SerializeToElement(field, field.GetType()) })
        {
            var outputs = new Dictionary<string, object> { ["n"] = actual };
            bool Number(ConditionType type) => ConditionEvaluator.Evaluate(
                new EdgeCondition { Type = type, Field = "n", Value = value }, outputs, null, null);

            Number(ConditionType.FieldEquals).Should().Be(order == 0);
            Number(ConditionType.FieldGreaterThan).Should().Be(order > 0);
            Number(ConditionType.FieldLessThan).Should().Be(order < 0);
        }
    }

    [Theory]
    [InlineData("1e-300", "2e-300", ConditionType.FieldLessThan)]
    [InlineData("1e400", "2e400", ConditionType.FieldLessThan)]
    [InlineData("9.99999999999999999999999999999999", "10", ConditionType.FieldLessThan)]
    [InlineData("-10.01", "-10", ConditionType.FieldLessThan)]
    [InlineData("100.00", "1e2", ConditionType.FieldEquals)]
    [InlineData("-0e400", "0", ConditionType.FieldEquals)]
    public void JsonNumbersCompareWithoutRoundingOrOverflow(string field, string value, ConditionType condition)
    {
        using var fieldDocument = JsonDocument.Parse(field);
        using var valueDocument = JsonDocument.Parse(value);
        var outputs = new Dictionary<string, object> { ["n"] = fieldDocument.RootElement };

        ConditionEvaluator.Evaluate(
            new EdgeCondition { Type = condition, Field = "n", Value = valueDocument.RootElement },
            outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void MembershipBooleanAndEmptiness()
    {
        Holds(ConditionType.In, "text", new[] { "Draft", "Ready" }).Should().BeTrue();
        Holds(ConditionType.NotIn, "text", new[] { "Draft" }).Should().BeTrue();
        Holds(ConditionType.NotIn, "text", new[] { "Ready" }).Should().BeFalse();
        Holds(ConditionType.IsTrue, "flag").Should().BeTrue();
        Holds(ConditionType.IsFalse, "flag").Should().BeFalse();
        Holds(ConditionType.IsTrue, "text").Should().BeFalse();
        Holds(ConditionType.FieldContains, "tags", "a").Should().BeTrue();
        Holds(ConditionType.FieldContainsAll, "tags", new[] { "a", "b" }).Should().BeTrue();
        Holds(ConditionType.FieldContainsAny, "tags", new[] { "z", "b" }).Should().BeTrue();
        Holds(ConditionType.FieldIsEmpty, "empty").Should().BeTrue();
        Holds(ConditionType.FieldIsNotEmpty, "tags").Should().BeTrue();
        Holds(ConditionType.FieldNotExists, "nothing").Should().BeTrue();
    }

    [Fact]
    public void PathsReachNestedFields_AndPreferAKeyThatItselfHasDots()
    {
        Holds(ConditionType.FieldEquals, "risk.level", "high").Should().BeTrue();
        Holds(ConditionType.FieldGreaterThan, "json.score", 6).Should().BeTrue();
        Holds(ConditionType.FieldEquals, "dotted.key", "literal").Should().BeTrue();
        Holds(ConditionType.FieldExists, "risk.absent").Should().BeFalse();
    }

    [Fact]
    public void AValueCanComeFromAnEarlierNodeOrTheGraphInput()
    {
        var services = TestServiceProvider.Create();
        var graph = new TestGraphBuilder().AddStartNode().AddEndNode().AddEdge("start", "end").Build();
        var context = new GraphContext("paths", graph, services);
        context.Channels["node_output:plan:port:0"].Set(new Dictionary<string, object> { ["budget"] = 3 });
        context.Channels["input:limit"].Set(10);

        bool Check(string valuePath) => ConditionEvaluator.Evaluate(
            new EdgeCondition { Type = ConditionType.FieldGreaterThan, Field = "number", ValuePath = valuePath },
            Outputs, context, null);

        Check("$nodes.plan.budget").Should().BeTrue();
        Check("$input.limit").Should().BeFalse();
        Check("$nodes.absent.budget").Should().BeFalse();
        ConditionEvaluator.Evaluate(
            new EdgeCondition { Type = ConditionType.FieldEquals, Field = "$nodes.plan.budget", Value = 3 },
            Outputs, context, null).Should().BeTrue();
    }

    [Fact]
    public async Task ANamedConditionDecidesAnEdge_AndAnUnknownNameFails()
    {
        var services = TestServiceProvider.Create(s =>
        {
            s.AddSingleton<IGraphNodeHandler<GraphContext>>(new SuccessHandler());
            s.AddSingleton<IGraphCondition, LongerThan>();
        });
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("source", "SuccessHandler")
            .AddHandlerNode("long", "SuccessHandler")
            .AddHandlerNode("short", "SuccessHandler")
            .AddEndNode()
            .AddEdge("start", "source")
            .AddEdge("source", "long", Custom("longer-than", 3))
            .AddEdge("source", "short", new EdgeCondition { Type = ConditionType.Default })
            .AddEdge("long", "end")
            .AddEdge("short", "end")
            .Build();
        var context = new GraphContext("custom", graph, services);

        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);

        context.GetNodeExecutionCount("long").Should().Be(1);
        context.GetNodeExecutionCount("short").Should().Be(0);
        var act = () => ConditionEvaluator.Evaluate(Custom("nope", 1), Outputs, context, graph.Edges[1]);
        act.Should().Throw<InvalidOperationException>().WithMessage("*'nope'*");

        static EdgeCondition Custom(string name, int length) =>
            new() { Type = ConditionType.Custom, Name = name, Args = length };
    }

    [Theory]
    [InlineData("success", "first")]
    [InlineData("other", "fallback")]
    public async Task ASwitchFollowsOnlyTheFirstCaseThatHolds(string input, string expected)
    {
        var services = TestServiceProvider.Create(s => s.AddSingleton<IGraphNodeHandler<GraphContext>>(new SuccessHandler()));
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("source", "SuccessHandler")
            .AddHandlerNode("first", "SuccessHandler")
            .AddHandlerNode("second", "SuccessHandler")
            .AddHandlerNode("fallback", "SuccessHandler")
            .AddEndNode()
            .AddEdge("start", "source")
            .AddEdge("first", "end")
            .AddEdge("second", "end")
            .AddEdge("fallback", "end")
            .Build();
        // Both cases hold for "success"; the lower priority wins.
        var routed = graph with
        {
            Edges =
            [
                .. graph.Edges,
                Case("second", 1, ConditionType.FieldStartsWith, "s"),
                Case("first", 0, ConditionType.FieldEquals, "success"),
                new Edge
                {
                    From = "source", To = "fallback", CaseGroup = "g", Priority = 2,
                    Condition = new EdgeCondition { Type = ConditionType.Default }
                }
            ]
        };
        var context = new GraphContext("switch", routed, services);
        context.Channels["input:input"].Set(input);

        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);

        foreach (var node in new[] { "first", "second", "fallback" })
            context.GetNodeExecutionCount(node).Should().Be(node == expected ? 1 : 0, node);

        static Edge Case(string to, int priority, ConditionType type, string value) => new()
        {
            From = "source",
            To = to,
            CaseGroup = "g",
            Priority = priority,
            Condition = new EdgeCondition { Type = type, Field = "output", Value = value }
        };
    }

    [Fact]
    public async Task AnEdgeIsFollowedNoMoreThanItsLimit_ThenTheDefaultIs()
    {
        var services = TestServiceProvider.Create(s => s.AddSingleton<IGraphNodeHandler<GraphContext>>(new Counting()));
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("work", "Counting")
            .AddHandlerNode("after", "Counting")
            .AddEndNode()
            .AddEdge("start", "work")
            .AddEdge("after", "end")
            .Build();
        var looping = graph with
        {
            MaxIterations = 20,
            Edges =
            [
                .. graph.Edges,
                new Edge
                {
                    From = "work", To = "work", MaxTraversals = 2,
                    Condition = new EdgeCondition { Type = ConditionType.FieldExists, Field = "output" }
                },
                new Edge { From = "work", To = "after", Condition = new EdgeCondition { Type = ConditionType.Default } }
            ]
        };
        var context = new GraphContext("limit", looping, services);

        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);

        context.GetNodeExecutionCount("work").Should().Be(3);
        context.GetNodeExecutionCount("after").Should().Be(1);
    }

    [Fact]
    public void ConfigCarriesEveryNewMemberThroughCompileAndExport()
    {
        var graph = new GraphBuilder()
            .WithName("routes")
            .AddStartNode()
            .AddHandlerNode("a", "a", "H")
            .AddHandlerNode("b", "b", "H")
            .AddHandlerNode("c", "c", "H")
            .AddEndNode()
            .AddEdge("START", "a")
            .AddSwitch(
                "a",
                [
                    (new EdgeCondition { Type = ConditionType.In, Field = "kind", Value = new[] { "x", "y" }, IgnoreCase = true }, "b"),
                    (new EdgeCondition { Type = ConditionType.Custom, Name = "risk", Args = 7 }, "c"),
                    (new EdgeCondition { Type = ConditionType.FieldLessThan, Field = "cost", ValuePath = "$input.budget" }, "b"),
                    (new EdgeCondition { Type = ConditionType.FieldMatchesRegex, Field = "id", Value = "^a", RegexOptions = "Multiline", IgnoreCase = true }, "c"),
                    (new EdgeCondition { Type = ConditionType.IsTrue, Field = "ok" }, "b"),
                    (new EdgeCondition { Type = ConditionType.IsFalse, Field = "ok" }, "c")
                ],
                defaultTo: "END",
                maxTraversals: 4)
            .AddEdge("b", "END")
            .AddEdge("c", "END")
            .Build();

        var exported = new GraphConfigExporter().Export(graph);
        var json = JsonSerializer.Serialize(exported, GraphJsonUtilities.DefaultOptions);
        var reloaded = new GraphConfigCompiler().Compile(JsonSerializer.Deserialize<GraphConfig>(json, GraphJsonUtilities.DefaultOptions)!);

        JsonSerializer.Serialize(new GraphConfigExporter().Export(reloaded), GraphJsonUtilities.DefaultOptions).Should().Be(json);
        var routes = reloaded.Edges.Where(edge => edge.From == "a").ToList();
        routes.Should().HaveCount(7);
        routes.Should().OnlyContain(edge => edge.CaseGroup == "switch0" && edge.MaxTraversals == 4);
        routes.Select(edge => edge.Priority).Should().Equal(0, 1, 2, 3, 4, 5, 6);
        routes[0].Condition!.IgnoreCase.Should().BeTrue();
        routes[1].Condition!.Name.Should().Be("risk");
        routes[2].Condition!.ValuePath.Should().Be("$input.budget");
        routes[3].Condition!.RegexOptions.Should().Be("IgnoreCase,Multiline");
        routes[3].Condition!.IgnoreCase.Should().BeTrue();
    }

    [Fact]
    public void ValidationRefusesRoutingThatCannotWork()
    {
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddEndNode()
            .AddEdge("start", "end", new EdgeCondition { Type = ConditionType.Custom })
            .Build();
        var broken = graph with
        {
            Edges =
            [
                .. graph.Edges,
                new Edge
                {
                    From = "start", To = "end", MaxTraversals = 0,
                    Condition = new EdgeCondition { Type = ConditionType.In, Field = "x", Value = "single" }
                },
                new Edge
                {
                    From = "start", To = "end",
                    Condition = new EdgeCondition { Type = ConditionType.FieldEquals, Field = "x", Value = 1, ValuePath = "$input.y" }
                }
            ]
        };

        GraphValidator.Validate(broken).Errors.Select(error => error.Code).Should().Contain(
            ["CONDITION_NAME_REQUIRED", "CONDITION_LIST_REQUIRED", "EDGE_MAX_TRAVERSALS", "CONDITION_TWO_VALUES"]);
    }

    private sealed class Counting : IGraphNodeHandler<GraphContext>
    {
        private int _count;

        public string HandlerName => "Counting";

        public Task<NodeExecutionResult> ExecuteAsync(
            GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default) =>
            Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
                output: new Dictionary<string, object> { ["output"] = ++_count },
                duration: TimeSpan.FromMilliseconds(1),
                metadata: new NodeExecutionMetadata()));
    }

    private sealed class LongerThan : IGraphCondition
    {
        public string Name => "longer-than";

        public bool Evaluate(GraphConditionContext context) =>
            context.NodeOutputs?["output"] is string text && text.Length > (int)context.Args!;
    }
}
