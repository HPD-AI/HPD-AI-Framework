using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;
using HPD.Graph.SourceGenerator;
using HPD.Graph.Tests.Helpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace HPD.Graph.Tests.Expressions;

/// <summary>
/// Bare arrays as lists, the options-last rule, the readers, the reference collector and the boolean check.
/// </summary>
public class ExpressionSyntaxTests
{
    // Bare arrays

    [Fact]
    public void ABareArrayInOperandPositionIsAListOfExpressions()
    {
        var expression = (OperatorExpression)ExpressionJson.Parse("""{"in": ["${x}", ["a", "b"]]}""");

        expression.Arguments[1].Should().Be(Expression.Operator("list", Expression.Constant("a"), Expression.Constant("b")));
        expression.Should().Be(ExpressionJson.Parse("""{"in": ["${x}", {"list": ["a", "b"]}]}"""));
        Expr.Holds(expression, new Dictionary<string, object> { ["x"] = "b" }).Should().BeTrue();
        Expr.Holds(expression, new Dictionary<string, object> { ["x"] = "c" }).Should().BeFalse();
    }

    [Fact]
    public void ABareArrayHoldsExpressionsAndNests()
    {
        var outputs = new Dictionary<string, object> { ["n"] = 2 };
        Evaluate("""["${n}", {"add": ["${n}", 1]}, ["x"]]""", outputs).Should().Be("""[2,3,["x"]]""");
        Evaluate("""[]""", outputs).Should().Be("[]");
    }

    [Fact]
    public void AnOperatorsOwnArrayIsItsArgumentList_SoOneListArgumentIsDoubled()
    {
        Evaluate("""{"length": [[1, 2, 3]]}""").Should().Be("3");
        ExpressionRegistry.BuiltIn.Check(ExpressionJson.Parse("""{"length": [1, 2, 3]}"""))
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.Arity);
        Evaluate("""{"sum": [[1, 2, {"mul": [2, 3]}]]}""").Should().Be("9");
    }

    [Fact]
    public void EachListSpellingIsWrittenBackAsItWasRead()
    {
        ExpressionJson.ToJson(ExpressionJson.Parse("""["a", "${b}"]""")).Should().Be("""["a","${b}"]""");
        ExpressionJson.ToJson(ExpressionJson.Parse("""{"list": ["a", "${b}"]}""")).Should().Be("""{"list":["a","${b}"]}""");
        ExpressionJson.ToJson(ExpressionJson.Parse("""{"literal": ["a", "${b}"]}""")).Should().Be("""{"literal":["a","${b}"]}""");
        ExpressionJson.ToJson(Expression.Operator("list", Expression.Constant(1))).Should().Be("""{"list":[1]}""");
    }

    [Theory]
    [InlineData("""{"in": ["${x}", ["a", {"nope": []}]]}""", "$.in[1][1].nope")]
    [InlineData("""{"in": ["${x}", {"list": ["a", {"nope": []}]}]}""", "$.in[1].list[1].nope")]
    [InlineData("""[1, [2, {"nope": []}]]""", "$[1][1].nope")]
    [InlineData("""{"list": [1, {"list": [2, {"nope": []}]}]}""", "$.list[1].list[1].nope")]
    [InlineData("""{"switch": ["${s}", [["a", {"nope": []}]], 0]}""", "$.switch[1][0][1].nope")]
    public void IssueLocationsFollowTheJsonAsWritten(string json, string at) =>
        ExpressionRegistry.BuiltIn.Check(ExpressionJson.Parse(json))
            .Should().ContainSingle().Which.At.Should().Be(at);

    [Fact]
    public void AnIssueInsideABareArrayLocatesTheElement()
    {
        var issue = ExpressionRegistry.BuiltIn.Check(ExpressionJson.Parse("""{"pick": ["${xs}", ["ok", {"length": 5}]]}"""))
            .Should().ContainSingle().Which;
        issue.At.Should().Be("$.pick[1][1].length[0]");
        issue.Operator.Should().Be("length");
    }

    [Fact]
    public void AMalformedElementOfABareArrayIsReportedWhereItIs() =>
        ((Action)(() => ExpressionJson.Parse("""[1, {"a": 1, "b": 2}]"""))).Should().Throw<JsonException>().WithMessage("$[1]*");

    // Options last

    [Theory]
    [InlineData("""{"equals": ["${a}", "x", {"ignoreCase": true}]}""", 2, true)]
    [InlineData("""{"equals": ["${a}", "x", {}]}""", 2, true)]
    [InlineData("""{"formatNumber": ["${a}", {"grouping": true}]}""", 1, true)]
    [InlineData("""{"formatNumber": ["${a}", 2, {"grouping": true}]}""", 2, true)]
    [InlineData("""{"equals": ["${a}", {"literal": {"ignoreCase": true}}]}""", 2, false)]
    [InlineData("""{"get": ["${a}", "b"]}""", 2, false)]
    public void TheLastArgumentIsOptionsExactlyWhenEveryKeyIsADeclaredOption(string json, int operands, bool options)
    {
        var expression = (OperatorExpression)ExpressionJson.Parse(json);
        expression.Arguments.Should().HaveCount(operands);
        (expression.Options is not null).Should().Be(options);
        ExpressionJson.Parse(ExpressionJson.ToJson(expression)).Should().Be(expression);
    }

    [Fact]
    public void AnObjectWithAKeyThatIsNotAnOptionIsAnOperand()
    {
        // {"ignoreCase": true, "x": 1} is not options of equals, so it reads as an expression, which has two keys.
        var read = () => ExpressionJson.Parse("""{"equals": ["${a}", "x", {"ignoreCase": true, "x": 1}]}""");
        read.Should().Throw<JsonException>().WithMessage("*exactly one key*");

        // An options object of an operator that has no options reads as a call to an operator of that name.
        ExpressionRegistry.BuiltIn.Check(ExpressionJson.Parse("""{"add": [1, {"ignoreCase": true}]}"""))
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.UnknownOperator);
    }

    [Fact]
    public void OptionsBuiltInCodeAreChecked()
    {
        var noOptions = Expr.OpWith("add", """{"ignoreCase": true}""", Expr.V(1), Expr.V(2));
        ExpressionRegistry.BuiltIn.Check(noOptions).Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.Arity);
        var evaluate = () => ExpressionEvaluator.Evaluate(noOptions, new ExpressionScope());
        evaluate.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.Arity);

        var unknown = Expr.OpWith("equals", """{"ignoreCas": true}""", Expr.V("a"), Expr.V("A"));
        ExpressionRegistry.BuiltIn.Check(unknown).Should().ContainSingle(issue =>
            issue.Code == ExpressionErrorCode.Arity && issue.Message.Contains("ignoreCase"));

        var construct = () => Expression.Operator("equals", JsonDocument.Parse("[1]").RootElement, Expr.V(1), Expr.V(1));
        construct.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void OptionNamesAreNeverOperatorNames()
    {
        var operators = ExpressionOperators.Descriptors.Select(descriptor => descriptor.Name).ToHashSet();
        ExpressionOperators.Descriptors.SelectMany(descriptor => descriptor.Options)
            .Where(option => operators.Contains(option.Name)).Should().BeEmpty();
    }

    [Fact]
    public void AFunctionMayNotTakeAnOptionsName()
    {
        var act = () => ExpressionRegistry.Create([new Named("ignoreCase")]);
        act.Should().Throw<ArgumentException>().WithMessage("*option*");
    }

    [Fact]
    public void TheGeneratorRejectsAnOptionNamedLikeAnOperator()
    {
        const string source = """
            namespace HPD.Graph.Abstractions.Expressions;

            [System.AttributeUsage(System.AttributeTargets.Field)]
            public sealed class ExpressionOperatorAttribute(int category, int min, int max, int result) : System.Attribute;

            [System.AttributeUsage(System.AttributeTargets.Field, AllowMultiple = true)]
            public sealed class ExpressionOptionAttribute(string name, int type, string description) : System.Attribute;

            public static partial class ExpressionOperators
            {
                [ExpressionOperator(0, 1, 1, 1)]
                public const string Size = "size";

                [ExpressionOperator(0, 1, 1, 1)]
                [ExpressionOption("size", 1, "clashes")]
                public const string Trim = "trim";
            }
            """;
        var compilation = CSharpCompilation.Create(
            "OptionClash",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CSharpGeneratorDriver.Create(new ExpressionOperatorTableGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);

        diagnostics.Should().ContainSingle(diagnostic => diagnostic.Id == "HPDG010" &&
            diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.GetMessage().Contains("'size'"));
    }

    // Readers

    [Fact]
    public void AnExpressionReadsFromTextAnElementOrANode()
    {
        const string json = """{"gt": ["${a}", 1]}""";
        var expected = ExpressionJson.Parse(json);

        using var document = JsonDocument.Parse(json);
        ExpressionJson.Read(document.RootElement).Should().Be(expected);
        ExpressionJson.Read(JsonNode.Parse(json)).Should().Be(expected);
        ExpressionJson.Read((JsonNode?)null).Should().Be(Expression.Constant(null));
        ExpressionJson.Read(JsonValue.Create("${a.b}")).Should().Be(Expression.Path("a.b"));
    }

    // References

    [Fact]
    public void CollectFindsEveryReferenceInOrder()
    {
        var expression = ExpressionJson.Parse("""
            {"all": [
              {"gt": ["${$nodes.plan.budget[0]}", "${$input.limit}"]},
              {"some": ["${tickets}", {"equals": ["${item.owner[\"name\"]}", "Ticket ${id}"]}]},
              {"exists": "${tickets}"}
            ]}
            """);

        var references = ExpressionReference.Collect(expression);

        references.Select(reference => (reference.Kind, reference.Name, ExpressionJson.Reference(reference.Reference)))
            .Should().Equal(
                (ExpressionReferenceKind.Node, "plan", "${$nodes.plan.budget[0]}"),
                (ExpressionReferenceKind.Input, "limit", "${$input.limit}"),
                (ExpressionReferenceKind.Output, null, "${tickets}"),
                (ExpressionReferenceKind.Item, null, "${item.owner[\"name\"]}"),
                (ExpressionReferenceKind.Output, null, "${id}"),
                (ExpressionReferenceKind.Output, null, "${tickets}"));
        references[0].Path.Should().Equal(new PathSegment("budget", null, false), new PathSegment(null, 0, false));
        references[1].Path.Should().BeEmpty();
        references[3].Path.Should().Equal(new PathSegment("owner", null, false), new PathSegment("name", null, true));
        references[2].Path.Should().Equal(new PathSegment("tickets", null, false));
    }

    [Fact]
    public void CollectReadsAQuotedRootAsAnOutput_AndALiteralHasNoReferences()
    {
        ExpressionReference.Collect(Expression.Path("[\"$nodes\"].x")).Single().Kind.Should().Be(ExpressionReferenceKind.Output);
        ExpressionReference.Collect(ExpressionJson.Parse("""{"literal": ["${a}"]}""")).Should().BeEmpty();
        ExpressionReference.Collect(ExpressionJson.Parse("\"$${a}\"")).Should().BeEmpty();
        ExpressionReference.Collect(ExpressionJson.Parse("\"${item}\"")).Single().Path.Should().BeEmpty();
    }

    // Boolean results

    [Theory]
    [InlineData("""{"gt": ["${a}", 1]}""", true)]
    [InlineData("""{"all": [true, "${b}"]}""", true)]
    [InlineData("""{"not": "${b}"}""", true)]
    [InlineData("""{"some": ["${xs}", {"gt": ["${item}", 1]}]}""", true)]
    [InlineData("true", true)]
    [InlineData("\"${flag}\"", false)]
    [InlineData("""{"add": [1, 2]}""", false)]
    [InlineData("""{"if": [true, true, false]}""", false)]
    [InlineData("\"yes\"", false)]
    [InlineData("""{"unknownFunction": []}""", false)]
    public void ReturnsBooleanUsesTheDeclaredResultTypes(string json, bool boolean) =>
        ExpressionRegistry.BuiltIn.ReturnsBoolean(ExpressionJson.Parse(json)).Should().Be(boolean);

    [Fact]
    public void AFunctionsDeclaredResultCounts()
    {
        var registry = ExpressionRegistry.Create([new Named("isVip")]);
        registry.ReturnsBoolean(ExpressionJson.Parse("""{"isVip": []}""")).Should().BeTrue();
        registry.ResultType(ExpressionJson.Parse("""{"length": "${x}"}""")).Should().Be(ExpressionTypes.Number);
        registry.ResultType(ExpressionJson.Parse("\"n=${n}\"")).Should().Be(ExpressionTypes.Text);
    }

    // Metadata for checkers

    [Theory]
    [InlineData("""{"options": "ignoreCase,multiline"}""")]
    [InlineData("""{"options": ["ignoreCase", "multiline"]}""")]
    public void ACommaListOptionIsTextOrAListOfText(string options)
    {
        var json = $$"""{"matches": ["${text}", "^b", {{options}}]}""";
        var expression = ExpressionJson.Parse(json);

        ExpressionRegistry.BuiltIn.Check(expression).Should().BeEmpty();
        Expr.Holds(expression, new Dictionary<string, object> { ["text"] = "a\nB" }).Should().BeTrue();
        ExpressionJson.Parse(ExpressionJson.ToJson(expression)).Should().Be(expression);
    }

    [Theory]
    [InlineData("""{"options": ["ignoreCase", "loud"]}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"options": ["ignoreCase", 1]}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"options": true}""", ExpressionErrorCode.TypeMismatch)]
    public void EachListedValueIsChecked(string options, ExpressionErrorCode code)
    {
        var expression = ExpressionJson.Parse($$"""{"matches": ["${text}", "^b", {{options}}]}""");
        ExpressionRegistry.BuiltIn.Check(expression).Should().ContainSingle(issue => issue.Code == code && issue.Operator == "matches");
        var run = () => Expr.Holds(expression, new Dictionary<string, object> { ["text"] = "b" });
        run.Should().Throw<ExpressionException>().Which.Code.Should().Be(code);
    }

    [Fact]
    public void OnlyACommaListOptionTakesAList() =>
        ExpressionRegistry.BuiltIn.Check(ExpressionJson.Parse("""{"equals": ["${a}", "b", {"ignoreCase": [true]}]}"""))
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.TypeMismatch && issue.Operator == "equals");

    [Fact]
    public void AnOptionSaysWhetherItsValuesCombineInACommaList()
    {
        var options = ExpressionOperators.Descriptor("matches")!.Option("options")!;
        options.CommaList.Should().BeTrue();
        options.Values.Should().Contain("multiline");
        ExpressionOperators.Descriptor("equals")!.Option("ignoreCase")!.CommaList.Should().BeFalse();

        var schema = ExpressionSchema.Generate(ExpressionRegistry.BuiltIn)["$defs"]!["op.matches"]!["properties"]!["matches"]!
            ["anyOf"]![1]!["prefixItems"]![2]!["properties"]!["options"]!;
        schema["x-hpd-comma-list"]!.GetValue<bool>().Should().BeTrue();
        schema["enum"].Should().BeNull();
        schema["anyOf"]![1]!["items"]!["enum"]!.AsArray().Should().HaveCount(5);

        ExpressionRegistry.BuiltIn.Check(Expr.Parse("""{"matches": ["${a}", "x", {"options": "ignoreCase, multiline"}]}"""))
            .Should().BeEmpty();
        ExpressionRegistry.BuiltIn.Check(Expr.Parse("""{"matches": ["${a}", "x", {"options": "ignoreCase,loud"}]}"""))
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.InvalidArgument && issue.Operator == "matches");
    }

    [Fact]
    public void ADescriptorSaysWhetherItReturnsABoolean()
    {
        ExpressionOperators.Descriptor("gt")!.ReturnsBoolean.Should().BeTrue();
        ExpressionOperators.Descriptor("all")!.ReturnsBoolean.Should().BeTrue();
        ExpressionOperators.Descriptor("add")!.ReturnsBoolean.Should().BeFalse();
        ExpressionOperators.Descriptor("if")!.ReturnsBoolean.Should().BeFalse();
        new Named("isVip").Descriptor.ReturnsBoolean.Should().BeTrue();

        var definitions = ExpressionSchema.Generate(ExpressionRegistry.BuiltIn)["$defs"]!;
        definitions["op.gt"]!["x-hpd-returns-boolean"]!.GetValue<bool>().Should().BeTrue();
        definitions["op.add"]!["x-hpd-returns-boolean"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public void FieldPositionsAndTheirShapesAreInTheDescriptor()
    {
        ExpressionOperators.Descriptor("get")!.FieldShape(1).Should().Be(FieldShapes.Path);
        ExpressionOperators.Descriptor("get")!.FieldShape(0).Should().Be(FieldShapes.None);
        ExpressionOperators.Descriptor("pick")!.FieldShape(1).Should().Be(FieldShapes.Path | FieldShapes.PathList | FieldShapes.Renames);
        ExpressionOperators.Descriptor("sort")!.FieldShape(1).Should().Be(FieldShapes.Path | FieldShapes.PathList);
        ExpressionOperators.Descriptor("sum")!.FieldShape(1).Should().Be(FieldShapes.Path);
        ExpressionOperators.Descriptor("filter")!.IsField(1).Should().BeFalse();

        var get = ExpressionSchema.Generate(ExpressionRegistry.BuiltIn)["$defs"]!["op.get"]!["properties"]!["get"]!;
        get["prefixItems"]![1]!["x-hpd-field-shapes"]!.AsArray().Select(shape => shape!.GetValue<string>())
            .Should().Equal("path");
    }

    [Theory]
    [InlineData("""{"get": ["${m}", "a.."]}""", "get")]
    [InlineData("""{"pick": ["${xs}", ["ok", "a."]]}""", "pick")]
    [InlineData("""{"pick": ["${xs}", {"literal": ["ok", "a."]}]}""", "pick")]
    [InlineData("""{"pick": ["${xs}", {"literal": {"who": "a[x]"}}]}""", "pick")]
    [InlineData("""{"pick": ["${xs}", {"object": ["who", "a[x]"]}]}""", "pick")]
    [InlineData("""{"sort": ["${xs}", ["id", "a..b"]]}""", "sort")]
    [InlineData("""{"sort": ["${xs}", {"desc": "a..b"}]}""", "desc")]
    [InlineData("""{"sum": ["${xs}", "a..b"]}""", "sum")]
    public void PathsAtFieldPositionsAreCheckedInEveryShape(string json, string op) =>
        ExpressionRegistry.BuiltIn.Check(Expr.Parse(json))
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.InvalidPath && issue.Operator == op);

    [Fact]
    public void AListIsNotReadAsPathsWhereOnlyOnePathGoes() =>
        ExpressionRegistry.BuiltIn.Check(Expr.Parse("""{"sum": ["${xs}", ["a..b"]]}"""))
            .Should().NotContain(issue => issue.Code == ExpressionErrorCode.InvalidPath);

    // Checking in item context, and the operator an issue concerns

    [Fact]
    public void AnExpressionCanBeCheckedAsIfEvaluatedPerItem()
    {
        var perItem = Expr.Parse("""{"gt": ["${item.estimate}", 5]}""");

        ExpressionRegistry.BuiltIn.Check(perItem, inItem: true).Should().BeEmpty();
        var outside = ExpressionRegistry.BuiltIn.Check(perItem).Should().ContainSingle().Which;
        outside.Code.Should().Be(ExpressionErrorCode.InvalidArgument);
        outside.At.Should().Be("$.gt[0]");
        outside.Operator.Should().BeNull();

        var validate = () => ExpressionRegistry.BuiltIn.Validate(perItem, inItem: true);
        validate.Should().NotThrow();
    }

    [Fact]
    public void AnIssueNamesTheOperatorItConcerns()
    {
        var issues = ExpressionRegistry.BuiltIn.Check(Expr.Parse(
            """{"all": [{"nope": []}, {"gt": [1]}, {"length": 5}, {"equals": ["${a}", "x", {"loud": true}]}, {"gt": [1, "x"]}]}"""));

        issues.Select(issue => (issue.Code, issue.Operator, issue.At)).Should().Equal(
            (ExpressionErrorCode.UnknownOperator, "nope", "$.all[0].nope"),
            (ExpressionErrorCode.Arity, "gt", "$.all[1].gt"),
            (ExpressionErrorCode.TypeMismatch, "all", "$.all[2]"), // length returns a number, all takes booleans
            (ExpressionErrorCode.TypeMismatch, "length", "$.all[2].length[0]"),
            // {"loud": true} is not a declared option, so it is a third operand: a call to an operator named loud.
            (ExpressionErrorCode.Arity, "equals", "$.all[3].equals"),
            (ExpressionErrorCode.UnknownOperator, "loud", "$.all[3].equals[2].loud"),
            (ExpressionErrorCode.TypeMismatch, "gt", "$.all[4].gt"));

        var validate = () => ExpressionRegistry.BuiltIn.Validate(Expr.Parse("""{"gt": [1]}"""));
        validate.Should().Throw<ExpressionException>().Which.Operator.Should().Be("gt");
    }

    [Fact]
    public void SwitchCasesAreWrittenAsBareArrays()
    {
        ExpressionOperators.Descriptor("switch")!.Description.Should().Contain("[[match, result], ...]");
        var choose = """{"switch": ["${s}", [["a", 1], ["b", 2]], 0]}""";
        Evaluate(choose, new Dictionary<string, object> { ["s"] = "b" }).Should().Be("2");
        Evaluate(choose, new Dictionary<string, object> { ["s"] = "z" }).Should().Be("0");
    }

    private sealed class Named(string name) : IGraphFunction
    {
        public OperatorDescriptor Descriptor { get; } = new(
            name, OperatorCategory.Function, 0, 0, [], ExpressionTypes.Boolean, false, false, null, "", [], [], []);

        public JsonElement Invoke(GraphFunctionContext context) => JsonSerializer.SerializeToElement(true);
    }

    private static string Evaluate(string json, IReadOnlyDictionary<string, object>? outputs = null)
    {
        var value = ExpressionEvaluator.Evaluate(ExpressionJson.Parse(json), new ExpressionScope { Outputs = outputs });
        return value switch
        {
            ExactNumber number => number.ToString(),
            _ => JsonSerializer.Serialize(ExpressionValuesJson(value))
        };
    }

    // Lists and numbers as plain JSON for comparison.
    private static object? ExpressionValuesJson(object? value) => value switch
    {
        ExactNumber number => decimal.Parse(number.ToString(), System.Globalization.CultureInfo.InvariantCulture),
        System.Collections.IEnumerable list when value is not string and not JsonElement =>
            list.Cast<object?>().Select(ExpressionValuesJson).ToList(),
        _ => value
    };
}
