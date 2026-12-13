using System.Text.Json;
using FluentAssertions;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;
using static HPD.Graph.Tests.Expressions.ExpressionOperatorTests;

namespace HPD.Graph.Tests.Expressions;

/// <summary>Every case of 010's "Observed edge cases" table, with the result in its last column.</summary>
public class ObservedEdgeCaseTests
{
    private static readonly Dictionary<string, object> Data = new()
    {
        ["big"] = JsonDocument.Parse("9007199254740992").RootElement.Clone(),
        ["max"] = long.MaxValue,
        ["nothing"] = null!
    };

    [Theory]
    [InlineData("""{"div": [1, 0]}""", ExpressionErrorCode.DivisionByZero)]
    [InlineData("""{"div": [0, 0]}""", ExpressionErrorCode.DivisionByZero)]
    [InlineData("""{"mod": [5, 0]}""", ExpressionErrorCode.DivisionByZero)]
    [InlineData("""{"rem": [5, 0]}""", ExpressionErrorCode.DivisionByZero)]
    [InlineData("""{"intDiv": [5, 0]}""", ExpressionErrorCode.DivisionByZero)]
    [InlineData("""{"add": ["${nothing}", 1]}""", ExpressionErrorCode.MissingValue)]
    [InlineData("""{"add": ["${absent}", 1]}""", ExpressionErrorCode.MissingValue)]
    [InlineData("""{"add": ["5", 1]}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"add": ["abc", 1]}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"add": [true, 1]}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"add": [{"literal": [1, 2]}, 1]}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"mul": [1e308, 10]}""", ExpressionErrorCode.NumberOutOfRange)]
    [InlineData("""{"gt": ["5", 4]}""", ExpressionErrorCode.TypeMismatch)]
    public void FailuresHaveTheirCodes(string json, ExpressionErrorCode code) =>
        Fails(json, Data).Code.Should().Be(code);

    [Fact]
    public void ZeroPointOnePlusZeroPointTwoIsZeroPointThree()
    {
        Eval("""{"add": [0.1, 0.2]}""").Should().Be(ExactNumber.Parse("0.3"));
        ((bool)Eval("""{"equals": [{"add": [0.1, 0.2]}, 0.3]}""")!).Should().BeTrue();
    }

    [Fact]
    public void TwoToTheFiftyThirdPlusOneFromDataIsExact() =>
        Eval("""{"add": ["${big}", 1]}""", Data)!.ToString().Should().Be("9007199254740993");

    [Fact]
    public void Int64MaxPlusOneDoesNotWrap() =>
        Eval("""{"add": ["${max}", 1]}""", Data)!.ToString().Should().Be("9223372036854775808");

    [Fact]
    public void ModIsFlooredAndRemIsTruncated()
    {
        Eval("""{"mod": [-7, 3]}""").Should().Be((ExactNumber)2);
        Eval("""{"rem": [-7, 3]}""").Should().Be((ExactNumber)(-1));
    }

    [Fact]
    public void RoundTwoPointFiveIsThreeByDefault_AndTheModeIsSelectable()
    {
        Eval("""{"round": 2.5}""").Should().Be((ExactNumber)3);
        Eval("""{"round": [2.5, 0, "halfEven"]}""").Should().Be((ExactNumber)2);
    }

    [Fact]
    public void MulWithNoOperandsIsAnArityErrorAtLoad() =>
        ExpressionRegistry.BuiltIn.Check(ExpressionJson.Parse("""{"mul": []}"""))
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.Arity);
}

public class ArithmeticOperatorTests
{
    private static readonly Dictionary<string, object> Data = new()
    {
        ["price"] = 19.99m,
        ["qty"] = 3,
        ["text"] = "Ready",
        ["nothing"] = null!,
        ["json"] = JsonDocument.Parse("""{"n": 1.10}""").RootElement.Clone()
    };

    private static ExactNumber N(string text) => ExactNumber.Parse(text);

    [Theory]
    [InlineData("""{"add": [1, 2, 3.5]}""", "6.5")]
    [InlineData("""{"add": 7}""", "7")]
    [InlineData("""{"sub": [10, 0.01]}""", "9.99")]
    [InlineData("""{"mul": ["${price}", "${qty}"]}""", "59.97")]
    [InlineData("""{"mul": [2, 3, 4]}""", "24")]
    [InlineData("""{"div": [1, 3]}""", "0.3333333333333333333333333333333333")]
    [InlineData("""{"div": [10, 4]}""", "2.5")]
    [InlineData("""{"intDiv": [-7, 2]}""", "-4")]
    [InlineData("""{"neg": 5}""", "-5")]
    [InlineData("""{"abs": -2.5}""", "2.5")]
    [InlineData("""{"sign": -0.001}""", "-1")]
    [InlineData("""{"sign": 0}""", "0")]
    [InlineData("""{"add": ["${json.n}", 1]}""", "2.1")]
    [InlineData("""{"gt": [{"add": [{"mul": ["${price}", 2]}, 1]}, 40]}""", "True")]
    public void ArithmeticIsExact(string json, string expected) =>
        Eval(json, Data)!.ToString().Should().Be(expected);

    [Theory]
    [InlineData("""{"round": 2.4}""", "2")]
    [InlineData("""{"round": -2.5}""", "-3")]
    [InlineData("""{"round": [1.255, 2]}""", "1.26")]
    [InlineData("""{"round": [1234, -2]}""", "1200")]
    [InlineData("""{"round": [2.5, 0, "halfUp"]}""", "3")]
    [InlineData("""{"round": [-2.5, 0, "halfUp"]}""", "-2")]
    [InlineData("""{"round": [-2.5, 0, "halfDown"]}""", "-3")]
    [InlineData("""{"round": [2.1, 0, "up"]}""", "3")]
    [InlineData("""{"round": [2.9, 0, "down"]}""", "2")]
    [InlineData("""{"round": [-2.1, 0, "ceiling"]}""", "-2")]
    [InlineData("""{"round": [-2.1, 0, "floor"]}""", "-3")]
    [InlineData("""{"floor": -2.1}""", "-3")]
    [InlineData("""{"floor": [2.567, 2]}""", "2.56")]
    [InlineData("""{"ceil": 2.1}""", "3")]
    [InlineData("""{"ceil": [-2.567, 1]}""", "-2.5")]
    [InlineData("""{"truncate": -2.9}""", "-2")]
    [InlineData("""{"truncate": [2.999, 2]}""", "2.99")]
    [InlineData("""{"clamp": [15, 0, 10]}""", "10")]
    [InlineData("""{"clamp": [-1, 0, 10]}""", "0")]
    [InlineData("""{"clamp": [5, 0, 10]}""", "5")]
    public void RoundingFollowsItsModes(string json, string expected) =>
        Eval(json)!.ToString().Should().Be(expected);

    [Theory]
    [InlineData("""{"round": [2.5, 0, "sideways"]}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"round": [2.5, 0.5]}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"clamp": [1, 10, 0]}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"add": [1, "${text}"]}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"neg": "${nothing}"}""", ExpressionErrorCode.MissingValue)]
    public void ArithmeticReportsItsDomain(string json, ExpressionErrorCode code) =>
        Fails(json, Data).Code.Should().Be(code);

    [Fact]
    public void ANumberBeyondTheDigitLimitIsLimitExceeded_NotOutOfRange()
    {
        var failure = Fails("""{"div": [1, 7]}""", limits: ExpressionLimits.Default with { SignificantDigits = 10 });

        failure.Code.Should().Be(ExpressionErrorCode.LimitExceeded);
        failure.Limit.Should().Be("significantDigits");

        var range = Fails("""{"mul": [1.7976931348623157e308, 1.0000001]}""");
        range.Code.Should().Be(ExpressionErrorCode.NumberOutOfRange);
    }

    [Theory]
    [InlineData("""{"toNumber": "12.50"}""", "12.5")]
    [InlineData("""{"toNumber": "-1e3"}""", "-1000")]
    [InlineData("""{"toNumber": 4}""", "4")]
    [InlineData("""{"toInteger": "42"}""", "42")]
    [InlineData("""{"toInteger": [2.5, "halfEven"]}""", "2")]
    [InlineData("""{"toInteger": ["2.7", "down"]}""", "2")]
    [InlineData("""{"toText": 1e3}""", "1000")]
    [InlineData("""{"toText": 0.000001}""", "0.000001")]
    [InlineData("""{"toText": true}""", "true")]
    [InlineData("""{"toText": null}""", "")]
    [InlineData("""{"toText": "x"}""", "x")]
    [InlineData("""{"toText": {"literal": {"a": [1, "b"]}}}""", """{"a":[1,"b"]}""")]
    [InlineData("""{"toBoolean": "true"}""", "True")]
    [InlineData("""{"toBoolean": false}""", "False")]
    [InlineData("""{"formatNumber": [1234567.891, 2]}""", "1234567.89")]
    [InlineData("""{"formatNumber": [1234567.891, 2, {"grouping": true}]}""", "1,234,567.89")]
    [InlineData("""{"formatNumber": [-0.5, 0]}""", "-1")]
    [InlineData("""{"formatNumber": [3, 2]}""", "3.00")]
    [InlineData("""{"formatNumber": [999.999, 2, {"grouping": true}]}""", "1,000.00")]
    public void ConversionsAreExplicitAndStrict(string json, string expected) =>
        Eval(json)!.ToString().Should().Be(expected);

    [Theory]
    [InlineData("""{"toNumber": "0x10"}""")]
    [InlineData("""{"toNumber": "Infinity"}""")]
    [InlineData("""{"toNumber": "+1"}""")]
    [InlineData("""{"toNumber": " 1"}""")]
    [InlineData("""{"toInteger": 2.5}""")]
    [InlineData("""{"toBoolean": "yes"}""")]
    [InlineData("""{"toBoolean": "True"}""")]
    public void ConversionsRefuseWhatIsNotExactlyTheirForm(string json) =>
        Fails(json).Code.Should().Be(ExpressionErrorCode.InvalidArgument);

    [Fact]
    public void TextWithReferencesIsToText()
    {
        var data = new Dictionary<string, object> { ["n"] = 1.50m, ["ok"] = true, ["list"] = new[] { 1 } };

        Eval("\"n=${n}, ok=${ok}\"", data).Should().Be("n=1.5, ok=true");
        Fails("\"list=${list}\"", data).Code.Should().Be(ExpressionErrorCode.TypeMismatch);
    }

    [Fact]
    public void ConditionalValuesEvaluateOnlyWhatTheyChoose()
    {
        Eval("""{"if": [{"gt": ["${qty}", 2]}, "many", {"div": [1, 0]}]}""", Data).Should().Be("many");
        Eval("""{"if": [false, {"div": [1, 0]}, "few"]}""", Data).Should().Be("few");
        Fails("""{"if": ["${text}", 1, 2]}""", Data).Code.Should().Be(ExpressionErrorCode.TypeMismatch);

        Eval("""{"coalesce": ["${absent}", "${nothing}", "${text}", {"div": [1, 0]}]}""", Data).Should().Be("Ready");
        Eval("""{"coalesce": ["${absent}", null]}""", Data).Should().BeNull();

        var cases = """{"list": [{"list": ["Draft", 1]}, {"list": ["Ready", 2]}, {"list": ["Done", {"div": [1, 0]}]}]}""";
        Eval($$"""{"switch": ["${text}", {{cases}}, 0]}""", Data).Should().Be((ExactNumber)2);
        Eval($$"""{"switch": ["Other", {{cases.Replace("{\"div\": [1, 0]}", "3")}}, 0]}""", Data)!.ToString().Should().Be("0");
        Eval("""{"switch": [2, {"literal": [[1, "one"], [2, "two"]]}, "many"]}""", Data)!.ToString().Should().Be("two");
    }
}
