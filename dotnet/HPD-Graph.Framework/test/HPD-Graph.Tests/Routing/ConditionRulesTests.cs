using System.Text.Json;
using FluentAssertions;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Expressions;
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

/// <summary>
/// The rules edge conditions follow, ported from the former condition types to the operators that replace them.
/// </summary>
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

    // One operator over a field, with a value when the operator takes one.
    private static Expression On(string op, string field, object? value = null, bool ignoreCase = false)
    {
        var arguments = new List<Expression> { Expr.P(field) };
        if (ExpressionOperators.Descriptor(op)!.MinArity > 1)
            arguments.Add(Expr.V(value));
        return ignoreCase ? Expr.OpWith(op, """{"ignoreCase": true}""", [.. arguments]) : Expr.Op(op, [.. arguments]);
    }

    private static bool Holds(string op, string field, object? value = null, bool ignoreCase = false) =>
        Expr.Holds(On(op, field, value, ignoreCase), Outputs);

    private static ExpressionErrorCode Fails(string op, string field, object? value = null)
    {
        var act = () => Holds(op, field, value);
        return act.Should().Throw<ExpressionException>().Which.Code;
    }

    // Formerly every comparison of a missing field was silently false, even the negative ones. A failure is not false.
    [Theory]
    [InlineData("equals")]
    [InlineData("notEquals")]
    [InlineData("gt")]
    [InlineData("lte")]
    [InlineData("contains")]
    [InlineData("startsWith")]
    [InlineData("isEmpty")]
    [InlineData("isNotEmpty")]
    [InlineData("in")]
    [InlineData("notIn")]
    [InlineData("isTrue")]
    [InlineData("isFalse")]
    public void AMissingFieldIsMissingValue_ForEveryComparison_IncludingTheNegativeOnes(string op)
    {
        object value = op is "in" or "notIn" ? new[] { "x" } : op is "gt" or "lte" ? 1 : "x";

        Fails(op, "absent", value).Should().Be(ExpressionErrorCode.MissingValue);
    }

    [Fact]
    public void OnlyExistenceTestsHoldForAMissingField_AndNotDoesNotHideAFailure()
    {
        Holds("exists", "absent").Should().BeFalse();
        Holds("notExists", "absent").Should().BeTrue();
        Holds("isNull", "absent").Should().BeTrue();
        var act = () => Expr.Holds(Expr.Op("not", On("equals", "absent", "x")), Outputs);
        act.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.MissingValue);
    }

    [Fact]
    public void TextIsCaseSensitiveUnlessAskedOtherwise()
    {
        foreach (var op in new[] { "equals", "contains", "startsWith" })
        {
            Holds(op, "text", "ready").Should().BeFalse(op);
            Holds(op, "text", "ready", ignoreCase: true).Should().BeTrue(op);
        }
        Holds("in", "text", new[] { "READY" }, ignoreCase: true).Should().BeTrue();
        Expr.Holds(Expr.OpWith("matches", """{"options": "ignoreCase"}""", Expr.P("text"), Expr.V("^rea")), Outputs).Should().BeTrue();
    }

    // Formerly values of different kinds were neither equal nor unequal, so both were false. Now there is no implicit
    // conversion: comparing them is type_mismatch.
    [Fact]
    public void ValuesOfDifferentKindsAreTypeMismatch()
    {
        Fails("equals", "number", "5").Should().Be(ExpressionErrorCode.TypeMismatch);
        Fails("notEquals", "number", "5").Should().Be(ExpressionErrorCode.TypeMismatch);
        Fails("gt", "number", "1").Should().Be(ExpressionErrorCode.TypeMismatch);
        Fails("equals", "flag", "True").Should().Be(ExpressionErrorCode.TypeMismatch);
        // Numbers compare by value whatever their type.
        Holds("equals", "number", 5L).Should().BeTrue();
        Holds("notEquals", "number", 6.0).Should().BeTrue();
        // Null is no longer comparable: test for it.
        Fails("notEquals", "nothing", "x").Should().Be(ExpressionErrorCode.MissingValue);
        Holds("isNull", "nothing").Should().BeTrue();
    }

    // Formerly a single value was taken as a list of one; the second operand is now a list.
    [Fact]
    public void ContainsAnyAndAllTakeAList()
    {
        Holds("containsAll", "tags", new[] { "a" }).Should().BeTrue();
        Holds("containsAll", "tags", new[] { "zzz" }).Should().BeFalse();
        Holds("containsAny", "tags", new[] { "a" }).Should().BeTrue();
        Holds("containsAny", "tags", new[] { "zzz" }).Should().BeFalse();
        Holds("containsAny", "text", new[] { "Ready" }).Should().BeTrue();
        Fails("containsAny", "tags", "a").Should().Be(ExpressionErrorCode.TypeMismatch);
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
            bool Number(string op) => Expr.Holds(Expr.Op(op, Expr.P("n"), Expr.V(value)), outputs);

            Number("equals").Should().Be(order == 0);
            Number("gt").Should().Be(order > 0);
            Number("lt").Should().Be(order < 0);
        }
    }

    [Theory]
    [InlineData("1e-300", "2e-300", "lt")]
    [InlineData("1e400", "2e400", "lt")]
    [InlineData("9.99999999999999999999999999999999", "10", "lt")]
    [InlineData("-10.01", "-10", "lt")]
    [InlineData("100.00", "1e2", "equals")]
    [InlineData("-0e400", "0", "equals")]
    public void JsonNumbersCompareWithoutRoundingOrOverflow(string field, string value, string op)
    {
        using var fieldDocument = JsonDocument.Parse(field);
        var outputs = new Dictionary<string, object> { ["n"] = fieldDocument.RootElement };

        Expr.Holds(Expr.Parse($$"""{"{{op}}": ["${n}", {{value}}]}"""), outputs).Should().BeTrue();
    }

    [Fact]
    public void MembershipBooleanAndEmptiness()
    {
        Holds("in", "text", new[] { "Draft", "Ready" }).Should().BeTrue();
        Holds("notIn", "text", new[] { "Draft" }).Should().BeTrue();
        Holds("notIn", "text", new[] { "Ready" }).Should().BeFalse();
        Holds("isTrue", "flag").Should().BeTrue();
        Holds("isFalse", "flag").Should().BeFalse();
        Fails("isTrue", "text").Should().Be(ExpressionErrorCode.TypeMismatch);
        Holds("contains", "tags", "a").Should().BeTrue();
        Holds("containsAll", "tags", new[] { "a", "b" }).Should().BeTrue();
        Holds("containsAny", "tags", new[] { "z", "b" }).Should().BeTrue();
        Holds("isEmpty", "empty").Should().BeTrue();
        Holds("isNotEmpty", "tags").Should().BeTrue();
        Holds("notExists", "nothing").Should().BeTrue();
    }

    [Fact]
    public void PathsReachNestedFields_AndAKeyWithDotsIsBracketed()
    {
        Holds("equals", "risk.level", "high").Should().BeTrue();
        Holds("gt", "json.score", 6).Should().BeTrue();
        Holds("equals", "[\"dotted.key\"]", "literal").Should().BeTrue();
        Holds("exists", "dotted.key").Should().BeFalse();
        Holds("exists", "risk.absent").Should().BeFalse();
    }

    [Fact]
    public void AValueCanComeFromAnEarlierNodeOrTheGraphInput()
    {
        var services = TestServiceProvider.Create();
        var graph = new TestGraphBuilder().AddStartNode().AddEndNode().AddEdge("start", "end").Build();
        var context = new GraphContext("paths", graph, services);
        context.Channels["node_output:plan:port:0"].Set(new Dictionary<string, object> { ["budget"] = 3 });
        context.Channels["input:limit"].Set(10);

        bool Check(string valuePath) => Expr.Holds(Expr.Op("gt", Expr.P("number"), Expr.P(valuePath)), Outputs, context);

        Check("$nodes.plan.budget").Should().BeTrue();
        Check("$input.limit").Should().BeFalse();
        var absent = () => Check("$nodes.absent.budget");
        absent.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.MissingValue);
        Expr.Holds(Expr.Op("equals", Expr.P("$nodes.plan.budget"), Expr.V(3)), Outputs, context).Should().BeTrue();
    }

    [Fact]
    public async Task ARegisteredFunctionDecidesAnEdge_AndAnUnknownNameFailsBeforeAnythingRuns()
    {
        var services = TestServiceProvider.Create(s =>
        {
            s.AddSingleton<IGraphNodeHandler<GraphContext>>(new SuccessHandler());
            s.AddSingleton<IGraphFunction, LongerThan>();
        });
        TestGraphBuilder Graph(string function) => new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("source", "SuccessHandler")
            .AddHandlerNode("long", "SuccessHandler")
            .AddHandlerNode("short", "SuccessHandler")
            .AddEndNode()
            .AddEdge("start", "source")
            .AddEdge("source", "long", Expr.Op(function, Expr.P("output"), Expr.V(3)))
            .AddDefaultEdge("source", "short")
            .AddEdge("long", "end")
            .AddEdge("short", "end");
        var context = new GraphContext("custom", Graph("longer-than").Build(), services);

        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);

        context.GetNodeExecutionCount("long").Should().Be(1);
        context.GetNodeExecutionCount("short").Should().Be(0);

        var unknown = new GraphContext("unknown", Graph("nope").Build(), services);
        var act = () => new GraphOrchestrator<GraphContext>(services).ExecuteAsync(unknown);
        (await act.Should().ThrowAsync<ExpressionException>()).Which.Code.Should().Be(ExpressionErrorCode.UnknownOperator);
        unknown.GetNodeExecutionCount("source").Should().Be(0);
    }

    [Fact]
    public async Task AFailingConditionStopsTheGraph_ItIsNotTakenAsFalse()
    {
        var services = TestServiceProvider.Create(s => s.AddSingleton<IGraphNodeHandler<GraphContext>>(new SuccessHandler()));
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("source", "SuccessHandler")
            .AddHandlerNode("next", "SuccessHandler")
            .AddHandlerNode("fallback", "SuccessHandler")
            .AddEndNode()
            .AddEdge("start", "source")
            .AddEdge("source", "next", Expr.Op("gt", Expr.P("output"), Expr.V(4)))
            .AddDefaultEdge("source", "fallback")
            .AddEdge("next", "end")
            .AddEdge("fallback", "end")
            .Build();
        var context = new GraphContext("failing", graph, services);

        var act = () => new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);

        var failure = (await act.Should().ThrowAsync<ExpressionException>()).Which;
        failure.Code.Should().Be(ExpressionErrorCode.TypeMismatch);
        failure.Message.Should().Contain("'source' -> 'next'");
        context.GetNodeExecutionCount("next").Should().Be(0);
        context.GetNodeExecutionCount("fallback").Should().Be(0);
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
                Case("second", 1, "startsWith", "s"),
                Case("first", 0, "equals", "success"),
                new Edge { From = "source", To = "fallback", CaseGroup = "g", Priority = 2, IsDefault = true }
            ]
        };
        var context = new GraphContext("switch", routed, services);
        context.Channels["input:input"].Set(input);

        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);

        foreach (var node in new[] { "first", "second", "fallback" })
            context.GetNodeExecutionCount(node).Should().Be(node == expected ? 1 : 0, node);

        static Edge Case(string to, int priority, string op, string value) => new()
        {
            From = "source",
            To = to,
            CaseGroup = "g",
            Priority = priority,
            When = Expr.Op(op, Expr.P("output"), Expr.V(value))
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
                new Edge { From = "work", To = "work", MaxTraversals = 2, When = Expr.Op("exists", Expr.P("output")) },
                new Edge { From = "work", To = "after", IsDefault = true }
            ]
        };
        var context = new GraphContext("limit", looping, services);

        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);

        context.GetNodeExecutionCount("work").Should().Be(3);
        context.GetNodeExecutionCount("after").Should().Be(1);
    }

    [Fact]
    public void ConfigCarriesEveryMemberThroughCompileAndExport()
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
                    (Expr.OpWith("in", """{"ignoreCase": true}""", Expr.P("kind"), Expr.V(new[] { "x", "y" })), "b"),
                    (Expr.Op("risk", Expr.V(7)), "c"),
                    (Expr.Op("lt", Expr.P("cost"), Expr.P("$input.budget")), "b"),
                    (Expr.OpWith("matches", """{"options": "ignoreCase,multiline"}""", Expr.P("id"), Expr.V("^a")), "c"),
                    (Expr.Op("isTrue", Expr.P("ok")), "b"),
                    (Expr.Op("isFalse", Expr.P("ok")), "c")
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
        routes.Select(edge => edge.When).Should().Equal(graph.Edges.Where(edge => edge.From == "a").Select(edge => edge.When));
        ((OperatorExpression)routes[0].When!).Options!.Value.GetProperty("ignoreCase").GetBoolean().Should().BeTrue();
        ((OperatorExpression)routes[1].When!).Operator.Should().Be("risk");
        ((OperatorExpression)routes[2].When!).Arguments[1].Should().Be(Expr.P("$input.budget"));
        ((OperatorExpression)routes[3].When!).Options!.Value.GetProperty("options").GetString()
            .Should().Be("ignoreCase,multiline");
        routes[6].IsDefault.Should().BeTrue();
        routes[6].When.Should().BeNull();
    }

    [Fact]
    public void ValidationRefusesRoutingThatCannotWork()
    {
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddEndNode()
            .AddEdge("start", "end", Expr.Op("equals", Expr.P("x")))
            .Build();
        var broken = graph with
        {
            Edges =
            [
                .. graph.Edges,
                new Edge { From = "start", To = "end", MaxTraversals = 0, When = Expr.Op("in", Expr.P("x"), Expr.V("single")) },
                new Edge { From = "start", To = "end", IsDefault = true, When = Expr.Op("isTrue", Expr.P("x")) },
                new Edge { From = "start", To = "end", When = Expr.Op("nope", Expr.V(1)) }
            ]
        };

        // A graph is checked before its functions are registered, so an unknown name waits for the run.
        GraphValidator.Validate(broken).Errors.Select(error => error.Code).Should().Contain(
            ["EXPRESSION_ARITY", "EXPRESSION_TYPE_MISMATCH", "EDGE_MAX_TRAVERSALS", "DEFAULT_EDGE_CONDITION"])
            .And.NotContain("EXPRESSION_UNKNOWN_OPERATOR");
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

    private sealed class LongerThan : IGraphFunction
    {
        public OperatorDescriptor Descriptor { get; } = new(
            "longer-than", OperatorCategory.Function, 2, 2, [ExpressionTypes.Text, ExpressionTypes.Number],
            ExpressionTypes.Boolean, Approximate: false, AcceptsMissing: false, Symbol: null,
            "Whether text is longer than a length.", [], [], []);

        public JsonElement Invoke(GraphFunctionContext context) =>
            JsonSerializer.SerializeToElement(context.Arguments[0].GetString()!.Length > context.Arguments[1].GetInt32());
    }
}
