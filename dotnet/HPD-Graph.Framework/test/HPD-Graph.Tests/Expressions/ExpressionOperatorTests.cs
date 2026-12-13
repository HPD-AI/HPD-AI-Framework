using System.Text.Json;
using FluentAssertions;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;

namespace HPD.Graph.Tests.Expressions;

/// <summary>The comparison, logic and text operators, the evaluator's checks and the limits.</summary>
public class ExpressionOperatorTests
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
        ["json"] = JsonSerializer.SerializeToElement(new { score = 7, labels = new[] { "bug", "ui" } }),
        ["when"] = new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero),
        ["day"] = new DateOnly(2026, 12, 13),
        ["took"] = TimeSpan.FromMinutes(5)
    };

    internal static object? Eval(string json, IReadOnlyDictionary<string, object>? outputs = null, ExpressionLimits? limits = null) =>
        ExpressionEvaluator.Evaluate(ExpressionJson.Parse(json),
            new ExpressionScope { Outputs = outputs ?? Outputs, Limits = limits ?? ExpressionLimits.Default });

    internal static ExpressionException Fails(string json, IReadOnlyDictionary<string, object>? outputs = null, ExpressionLimits? limits = null)
    {
        var act = () => Eval(json, outputs, limits);
        return act.Should().Throw<ExpressionException>().Which;
    }

    private static bool Holds(string json) => (bool)Eval(json)!;

    [Theory]
    [InlineData("""{"equals": ["${text}", "Ready"]}""", true)]
    [InlineData("""{"equals": ["${text}", "ready"]}""", false)]
    [InlineData("""{"equals": ["${text}", "ready", {"ignoreCase": true}]}""", true)]
    [InlineData("""{"notEquals": ["${text}", "Draft"]}""", true)]
    [InlineData("""{"equals": ["${number}", 5.0]}""", true)]
    [InlineData("""{"equals": ["${tags}", {"literal": ["a", "b"]}]}""", true)]
    [InlineData("""{"equals": ["${risk}", {"literal": {"level": "high"}}]}""", true)]
    [InlineData("""{"equals": ["${json.labels}", {"list": ["bug", "ui"]}]}""", true)]
    [InlineData("""{"gt": ["${number}", 4]}""", true)]
    [InlineData("""{"gte": ["${number}", 5]}""", true)]
    [InlineData("""{"lt": ["${json.score}", 7]}""", false)]
    [InlineData("""{"lte": ["${json.score}", 7]}""", true)]
    [InlineData("""{"gt": ["${text}", "Draft"]}""", true)]
    [InlineData("""{"lt": ["${text}", "ready", {"ignoreCase": true}]}""", false)]
    [InlineData("""{"between": ["${number}", 5, 10]}""", true)]
    [InlineData("""{"between": ["${number}", 6, 10]}""", false)]
    public void ComparisonsCompareValuesOfOneType(string json, bool expected) =>
        Holds(json).Should().Be(expected);

    [Fact]
    public void DatesTimesAndDurationsOrder()
    {
        var outputs = new Dictionary<string, object>(Outputs)
        {
            ["earlier"] = new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero),
            ["sameInstant"] = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.FromHours(1)),
            ["yesterday"] = new DateOnly(2026, 12, 12),
            ["longer"] = TimeSpan.FromHours(1)
        };

        ((bool)Eval("""{"lt": ["${earlier}", "${when}"]}""", outputs)!).Should().BeTrue();
        ((bool)Eval("""{"equals": ["${sameInstant}", "${when}"]}""", outputs)!).Should().BeTrue();
        ((bool)Eval("""{"gt": ["${day}", "${yesterday}"]}""", outputs)!).Should().BeTrue();
        ((bool)Eval("""{"lt": ["${took}", "${longer}"]}""", outputs)!).Should().BeTrue();
        Fails("""{"lt": ["${day}", "${when}"]}""", outputs).Code.Should().Be(ExpressionErrorCode.TypeMismatch);
    }

    [Theory]
    [InlineData("""{"gt": ["5", 4]}""")]
    [InlineData("""{"gt": ["${text}", 4]}""")]
    [InlineData("""{"equals": ["${number}", "5"]}""")]
    [InlineData("""{"notEquals": ["${number}", "5"]}""")]
    [InlineData("""{"equals": ["${flag}", "true"]}""")]
    [InlineData("""{"gt": ["${flag}", false]}""")]
    [InlineData("""{"gt": ["${tags}", {"literal": []}]}""")]
    [InlineData("""{"isTrue": "${text}"}""")]
    [InlineData("""{"startsWith": ["${number}", "5"]}""")]
    [InlineData("""{"contains": ["${text}", 5]}""")]
    [InlineData("""{"in": ["${text}", "Ready"]}""")]
    [InlineData("""{"containsAny": ["${tags}", "a"]}""")]
    [InlineData("""{"isEmpty": "${number}"}""")]
    [InlineData("""{"all": [true, "yes"]}""")]
    [InlineData("""{"concat": ["a", 1]}""")]
    public void ThereIsNoImplicitConversion(string json) =>
        Fails(json).Code.Should().Be(ExpressionErrorCode.TypeMismatch);

    [Theory]
    [InlineData("""{"equals": ["${absent}", "x"]}""")]
    [InlineData("""{"notEquals": ["${absent}", "x"]}""")]
    [InlineData("""{"gt": ["${absent}", 1]}""")]
    [InlineData("""{"in": ["${absent}", {"literal": ["x"]}]}""")]
    [InlineData("""{"notIn": ["${absent}", {"literal": ["x"]}]}""")]
    [InlineData("""{"isTrue": "${absent}"}""")]
    [InlineData("""{"isFalse": "${absent}"}""")]
    [InlineData("""{"isEmpty": "${absent}"}""")]
    [InlineData("""{"isNotEmpty": "${absent}"}""")]
    [InlineData("""{"contains": ["${absent}", "x"]}""")]
    [InlineData("""{"startsWith": ["${absent}", "x"]}""")]
    [InlineData("""{"matches": ["${absent}", "x"]}""")]
    [InlineData("""{"equals": ["${nothing}", "x"]}""")]
    [InlineData("""{"isTrue": "${nothing}"}""")]
    [InlineData("""{"not": {"equals": ["${absent}", "x"]}}""")]
    [InlineData("\"${absent}\"")]
    public void AMissingOrNullOperandIsMissingValue_NotFalse(string json) =>
        Fails(json).Code.Should().Be(ExpressionErrorCode.MissingValue);

    [Fact]
    public void OnlyExistenceTestsAcceptAMissingPath()
    {
        Holds("""{"exists": "${text}"}""").Should().BeTrue();
        Holds("""{"exists": "${absent}"}""").Should().BeFalse();
        Holds("""{"exists": "${nothing}"}""").Should().BeFalse();
        Holds("""{"notExists": "${absent}"}""").Should().BeTrue();
        Holds("""{"notExists": "${nothing}"}""").Should().BeTrue();
        Holds("""{"notExists": "${risk.level}"}""").Should().BeFalse();
        Holds("""{"isNull": "${nothing}"}""").Should().BeTrue();
        Holds("""{"isNull": "${absent}"}""").Should().BeTrue();
        Holds("""{"isNull": "${number}"}""").Should().BeFalse();
    }

    [Fact]
    public void MembershipBooleanAndEmptiness()
    {
        Holds("""{"in": ["${text}", {"literal": ["Draft", "Ready"]}]}""").Should().BeTrue();
        Holds("""{"in": ["${text}", {"literal": ["READY"]}, {"ignoreCase": true}]}""").Should().BeTrue();
        Holds("""{"in": ["${number}", {"literal": ["5", 5.0]}]}""").Should().BeTrue();
        Holds("""{"notIn": ["${text}", {"literal": ["Draft"]}]}""").Should().BeTrue();
        Holds("""{"notIn": ["${text}", {"literal": ["Ready"]}]}""").Should().BeFalse();
        Holds("""{"isTrue": "${flag}"}""").Should().BeTrue();
        Holds("""{"isFalse": "${flag}"}""").Should().BeFalse();
        Holds("""{"isEmpty": "${empty}"}""").Should().BeTrue();
        Holds("""{"isEmpty": "  "}""").Should().BeTrue();
        Holds("""{"isEmpty": {"literal": {}}}""").Should().BeTrue();
        Holds("""{"isNotEmpty": "${tags}"}""").Should().BeTrue();
        Holds("""{"isNotEmpty": "${risk}"}""").Should().BeTrue();
    }

    [Fact]
    public void ContainmentCoversTextAndLists()
    {
        Holds("""{"contains": ["${text}", "ead"]}""").Should().BeTrue();
        Holds("""{"contains": ["${text}", "EAD"]}""").Should().BeFalse();
        Holds("""{"contains": ["${text}", "EAD", {"ignoreCase": true}]}""").Should().BeTrue();
        Holds("""{"contains": ["${tags}", "a"]}""").Should().BeTrue();
        Holds("""{"contains": ["${json.labels}", "bug"]}""").Should().BeTrue();
        Holds("""{"contains": ["${tags}", "z"]}""").Should().BeFalse();
        Holds("""{"containsAny": ["${tags}", {"literal": ["z", "b"]}]}""").Should().BeTrue();
        Holds("""{"containsAny": ["${tags}", {"literal": ["z"]}]}""").Should().BeFalse();
        Holds("""{"containsAll": ["${tags}", {"literal": ["a", "b"]}]}""").Should().BeTrue();
        Holds("""{"containsAll": ["${tags}", {"literal": ["a", "z"]}]}""").Should().BeFalse();
        Holds("""{"containsAny": ["${text}", {"literal": ["xyz", "dy"]}]}""").Should().BeTrue();
        Holds("""{"containsAll": ["${text}", {"literal": ["Re", "dy"]}]}""").Should().BeTrue();
        Holds("""{"startsWith": ["${text}", "Rea"]}""").Should().BeTrue();
        Holds("""{"startsWith": ["${text}", "rea"]}""").Should().BeFalse();
        Holds("""{"startsWith": ["${text}", "rea", {"ignoreCase": true}]}""").Should().BeTrue();
        Holds("""{"endsWith": ["${text}", "DY", {"ignoreCase": true}]}""").Should().BeTrue();
    }

    [Fact]
    public void RegularExpressionsMatch_WithOptions_AndABadPatternIsInvalid()
    {
        Holds("""{"matches": ["${text}", "^Rea"]}""").Should().BeTrue();
        Holds("""{"matches": ["${text}", "^rea"]}""").Should().BeFalse();
        Holds("""{"matches": ["${text}", "^rea", {"options": "ignoreCase"}]}""").Should().BeTrue();
        Holds("""{"matches": ["a\nb", "^b$", {"options": "multiline"}]}""").Should().BeTrue();
        Holds("""{"matches": ["a\nb", "^b$"]}""").Should().BeFalse();
        Fails("""{"matches": ["a", "("]}""").Code.Should().Be(ExpressionErrorCode.InvalidArgument);
    }

    [Fact]
    public void LogicShortCircuits()
    {
        Holds("""{"all": [{"isTrue": "${flag}"}, {"gt": ["${number}", 1]}]}""").Should().BeTrue();
        Holds("""{"all": [{"isFalse": "${flag}"}, {"gt": ["${absent}", 1]}]}""").Should().BeFalse();
        Holds("""{"any": [{"isTrue": "${flag}"}, {"gt": ["${absent}", 1]}]}""").Should().BeTrue();
        Holds("""{"any": [false, false]}""").Should().BeFalse();
        Holds("""{"not": {"isTrue": "${flag}"}}""").Should().BeFalse();
        Fails("""{"any": [false, {"gt": ["${absent}", 1]}]}""").Code.Should().Be(ExpressionErrorCode.MissingValue);
    }

    [Theory]
    [InlineData("""{"concat": ["a", "${text}", "!"]}""", "aReady!")]
    [InlineData("""{"lower": "${text}"}""", "ready")]
    [InlineData("""{"upper": "${text}"}""", "READY")]
    [InlineData("""{"trim": "  x  "}""", "x")]
    [InlineData("""{"substring": ["${text}", 1]}""", "eady")]
    [InlineData("""{"substring": ["${text}", 1, 3]}""", "ead")]
    [InlineData("""{"substring": ["${text}", 5]}""", "")]
    [InlineData("""{"join": [{"split": ["a,b,c", ","]}, "-"]}""", "a-b-c")]
    [InlineData("""{"join": ["${json.labels}", ", "]}""", "bug, ui")]
    [InlineData("""{"replace": ["a-b-c", "-", "+"]}""", "a+b+c")]
    [InlineData("""{"padStart": ["7", 3, "0"]}""", "007")]
    [InlineData("""{"padStart": ["7", 4, "ab"]}""", "aba7")]
    [InlineData("""{"padEnd": ["7", 3]}""", "7  ")]
    [InlineData("""{"padEnd": ["long", 2]}""", "long")]
    public void TextOperatorsBuildText(string json, string expected) =>
        Eval(json).Should().Be(expected);

    [Fact]
    public void TextOperatorsReportTheirDomain()
    {
        Eval("""{"indexOf": ["${text}", "ady"]}""").Should().Be((ExactNumber)2);
        Eval("""{"indexOf": ["${text}", "ADY", {"ignoreCase": true}]}""").Should().Be((ExactNumber)2);
        Eval("""{"indexOf": ["${text}", "z"]}""").Should().Be((ExactNumber)(-1));
        Eval("""{"split": ["a,b", ","]}""").Should().BeEquivalentTo(new object[] { "a", "b" });
        Fails("""{"substring": ["abc", 4]}""").Code.Should().Be(ExpressionErrorCode.InvalidArgument);
        Fails("""{"substring": ["abc", 1, 3]}""").Code.Should().Be(ExpressionErrorCode.InvalidArgument);
        Fails("""{"substring": ["abc", 1.5]}""").Code.Should().Be(ExpressionErrorCode.InvalidArgument);
        Fails("""{"substring": ["abc", -1]}""").Code.Should().Be(ExpressionErrorCode.InvalidArgument);
        Fails("""{"split": ["abc", ""]}""").Code.Should().Be(ExpressionErrorCode.InvalidArgument);
        Fails("""{"replace": ["abc", "", "x"]}""").Code.Should().Be(ExpressionErrorCode.InvalidArgument);
        Fails("""{"join": [{"literal": ["a", 1]}, ","]}""").Code.Should().Be(ExpressionErrorCode.TypeMismatch);
    }

    [Fact]
    public void ListBuildsAListFromExpressions()
    {
        var list = (IReadOnlyList<object?>)Eval("""{"list": ["${text}", 1, null]}""")!;
        list.Should().HaveCount(3);
        list[0].Should().Be("Ready");
        ((JsonElement)list[1]!).GetRawText().Should().Be("1");
        ((JsonElement)list[2]!).ValueKind.Should().Be(JsonValueKind.Null);
        Eval("""{"list": []}""").Should().BeEquivalentTo(Array.Empty<object>());
        Fails("""{"list": ["${absent}"]}""").Code.Should().Be(ExpressionErrorCode.MissingValue);
    }

    [Fact]
    public void AConditionMustComputeABoolean()
    {
        var act = () => ExpressionEvaluator.Test(ExpressionJson.Parse("\"${text}\""), new ExpressionScope { Outputs = Outputs });

        act.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.TypeMismatch);
        ExpressionEvaluator.Test(ExpressionJson.Parse("\"${flag}\""), new ExpressionScope { Outputs = Outputs })
            .Should().BeTrue();
    }

    [Fact]
    public void LimitsAreEnforcedAndNamed()
    {
        var deep = "true";
        for (var index = 0; index < 4; index++)
            deep = $$"""{"not": {{deep}}}""";
        var depth = Fails(deep, limits: ExpressionLimits.Default with { Depth = 3 });
        depth.Code.Should().Be(ExpressionErrorCode.LimitExceeded);
        depth.Limit.Should().Be("depth");

        var nodes = Fails("""{"all": [true, {"not": false}, {"not": false}]}""", limits: ExpressionLimits.Default with { Nodes = 2 });
        nodes.Limit.Should().Be("nodes");

        var list = Fails("""{"contains": [{"literal": [1, 2, 3]}, 1]}""", limits: ExpressionLimits.Default with { ListLength = 2 });
        list.Limit.Should().Be("listLength");
        Fails("""{"padStart": ["x", 1000000000]}""").Limit.Should().Be("listLength");

        var time = Fails("""{"matches": ["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!", "^(a+)+$"]}""",
            limits: ExpressionLimits.Default with { EvaluationTime = TimeSpan.FromMilliseconds(20) });
        time.Code.Should().Be(ExpressionErrorCode.LimitExceeded);
        time.Limit.Should().Be("evaluationTime");
    }
}

/// <summary>The registry's contracts and the checks made when an expression is loaded.</summary>
public class ExpressionRegistryTests
{
    private static IReadOnlyList<ExpressionIssue> Check(string json, ExpressionLimits? limits = null) =>
        ExpressionRegistry.BuiltIn.Check(ExpressionJson.Parse(json), limits);

    [Fact]
    public void EveryDescriptorHasAnImplementation_AndEveryImplementationADescriptor()
    {
        var described = ExpressionOperators.Descriptors.Select(descriptor => descriptor.Name).ToList();

        described.Should().OnlyHaveUniqueItems();
        described.Should().BeEquivalentTo(BuiltInOperators.Implementations.Keys);
    }

    [Fact]
    public void DescriptorsAreTheAttributesOnTheNameConstants()
    {
        var fields = typeof(ExpressionOperators).GetFields()
            .Where(field => field.IsLiteral && field.GetCustomAttributes(typeof(ExpressionOperatorAttribute), false).Length == 1)
            .ToList();

        fields.Select(field => (string)field.GetRawConstantValue()!).Should().Equal(
            ExpressionOperators.Descriptors.Select(descriptor => descriptor.Name));
        foreach (var field in fields)
        {
            var attribute = (ExpressionOperatorAttribute)field.GetCustomAttributes(typeof(ExpressionOperatorAttribute), false)[0];
            var descriptor = ExpressionOperators.Descriptor((string)field.GetRawConstantValue()!)!;
            descriptor.Category.Should().Be(attribute.Category);
            descriptor.MinArity.Should().Be(attribute.MinArity);
            descriptor.MaxArity.Should().Be(attribute.MaxArity < 0 ? null : attribute.MaxArity);
            descriptor.Operands.Should().Equal(attribute.Operands);
            descriptor.Result.Should().Be(attribute.Result);
            descriptor.Approximate.Should().Be(attribute.Approximate);
            descriptor.AcceptsMissing.Should().Be(attribute.AcceptsMissing);
            descriptor.Symbol.Should().Be(attribute.Symbol);
            descriptor.Description.Should().Be(attribute.Description).And.NotBeEmpty();
            descriptor.Options.Select(option => option.Name).Should().Equal(
                field.GetCustomAttributes(typeof(ExpressionOptionAttribute), false).Cast<ExpressionOptionAttribute>().Select(option => option.Name));
        }
    }

    [Fact]
    public void NamesNeverClash()
    {
        var names = ExpressionOperators.Descriptors.Select(descriptor => descriptor.Name).ToHashSet();

        names.Should().NotContain(["literal", "item"]);
        ExpressionOperators.Descriptors.SelectMany(descriptor => descriptor.Options).Select(option => option.Name)
            .Should().NotIntersectWith(names, "an options object is told from an operator by its keys");
    }

    [Theory]
    [InlineData("""{"nope": [1]}""", ExpressionErrorCode.UnknownOperator)]
    [InlineData("""{"equals": [1]}""", ExpressionErrorCode.Arity)]
    [InlineData("""{"equals": [1, 2, 3, 4]}""", ExpressionErrorCode.Arity)]
    [InlineData("""{"all": []}""", ExpressionErrorCode.Arity)]
    [InlineData("""{"not": [true, false]}""", ExpressionErrorCode.Arity)]
    [InlineData("""{"gt": ["5", 4]}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"isTrue": "yes"}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"isTrue": {"concat": ["a"]}}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"equals": ["${a}", null]}""", ExpressionErrorCode.MissingValue)]
    [InlineData("""{"equals": ["${a}", "x", {"ignoreCase": "yes"}]}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"matches": ["${a}", "x", {"options": "multiline,bogus"}]}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"equals": ["${item.x}", 1]}""", ExpressionErrorCode.InvalidArgument)]
    public void ProblemsAreFoundWhenLoaded(string json, ExpressionErrorCode code) =>
        Check(json).Select(issue => issue.Code).Should().Contain(code);

    [Fact]
    public void AValidExpressionHasNoProblems() =>
        Check("""{"all": [{"equals": ["${s}", "open", {"ignoreCase": true}]}, {"isNull": null}, {"gt": ["${n}", 1]}]}""")
            .Should().BeEmpty();

    [Fact]
    public void LimitsAreCheckedWhenLoaded()
    {
        Check("""{"not": {"not": {"not": true}}}""", ExpressionLimits.Default with { Depth = 2 })
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.LimitExceeded);
        Check("""{"all": [true, {"not": false}, {"not": false}]}""", ExpressionLimits.Default with { Nodes = 2 })
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.LimitExceeded);
    }

    [Fact]
    public void AnOptionsObjectIsTheLastArgumentAndRoundTrips()
    {
        var expression = (OperatorExpression)ExpressionJson.Parse("""{"equals": ["${a}", "x", {"ignoreCase": true}]}""");

        ExpressionSyntax.Options(expression)!.Value.GetProperty("ignoreCase").GetBoolean().Should().BeTrue();
        ExpressionSyntax.Operands(expression, ExpressionOperators.Descriptor("equals")).Should().HaveCount(2);
        ExpressionJson.ToJson(expression).Should().Be("""{"equals":["${a}","x",{"ignoreCase":true}]}""");
        expression.GetDescription().Should().Be("""a == "x" [ignoreCase]""");

        // In operand position an object is an operand, written as a literal.
        var operand = (OperatorExpression)ExpressionJson.Parse("""{"equals": ["${a}", {"literal": {"ignoreCase": true}}]}""");
        ExpressionSyntax.Options(operand).Should().BeNull();
        ExpressionJson.ToJson(operand).Should().Be("""{"equals":["${a}",{"literal":{"ignoreCase":true}}]}""");
    }

    [Fact]
    public void DescriptionsAreGeneratedFromTheRegistry()
    {
        ExpressionJson.Parse("""{"gte": ["${score}", 10]}""").GetDescription().Should().Be("score >= 10");
        ExpressionJson.Parse("""{"all": [{"equals": ["${s}", "open"]}, {"not": {"isTrue": "${ok}"}}]}""")
            .GetDescription().Should().Be("""(s == "open") and (not isTrue(ok))""");
        ExpressionJson.Parse("""{"between": ["${n}", 1, 5]}""").GetDescription().Should().Be("between(n, 1, 5)");
        ExpressionJson.Parse("""{"custom": ["${item.x}"]}""").GetDescription().Should().Be("custom(item.x)");
    }
}
