using System.Text.Json;
using FluentAssertions;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Graph.Tests.Expressions;

public class ExpressionModelTests
{
    [Theory]
    [InlineData("10")]
    [InlineData("9007199254740993")]
    [InlineData("1.50")]
    [InlineData("-1e400")]
    [InlineData("\"open\"")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("{\"literal\":{\"a\":1}}")]
    [InlineData("{\"literal\":[1,\"x\"]}")]
    [InlineData("\"${ticket.status}\"")]
    [InlineData("\"${$nodes.plan.budget}\"")]
    [InlineData("\"${item.price}\"")]
    [InlineData("\"${item}\"")]
    [InlineData("\"Ticket ${ticket.id} is ${ticket.status}.\"")]
    [InlineData("\"cost: $${price}\"")]
    [InlineData("\"$$${x}\"")]
    [InlineData("{\"gt\":[{\"add\":[\"${a.count}\",\"${b.count}\"]},10]}")]
    [InlineData("{\"now\":[]}")]
    public void TheJsonFormRoundTrips(string json)
    {
        var expression = ExpressionJson.Parse(json);

        ExpressionJson.ToJson(expression).Should().Be(json);
        ExpressionJson.Parse(ExpressionJson.ToJson(expression)).Should().Be(expression);
    }

    [Fact]
    public void TheModelHasFourShapes()
    {
        var expression = ExpressionJson.Parse(
            """{"all": [{"equals": ["${ticket.status}", "open"]}, {"contains": ["${item.labels}", {"literal": ["bug"]}]}]}""");

        var all = expression.Should().BeOfType<OperatorExpression>().Subject;
        all.Operator.Should().Be("all");
        var equals = all.Arguments[0].Should().BeOfType<OperatorExpression>().Subject;
        equals.Arguments[0].Should().Be(new PathExpression("ticket.status"));
        equals.Arguments[1].Should().BeOfType<LiteralExpression>().Which.Value.GetString().Should().Be("open");
        var contains = (OperatorExpression)all.Arguments[1];
        contains.Arguments[0].Should().Be(new ItemExpression("labels"));
        contains.Arguments[1].Should().BeOfType<LiteralExpression>().Which.Value.ValueKind.Should().Be(JsonValueKind.Array);
    }

    [Fact]
    public void ASingleArgumentMayBeWrittenWithoutTheList()
    {
        var shorthand = ExpressionJson.Parse("""{"not": {"isTrue": "${ok}"}}""");

        shorthand.Should().Be(ExpressionJson.Parse("""{"not": [{"isTrue": ["${ok}"]}]}"""));
        ExpressionJson.ToJson(shorthand).Should().Be("""{"not":[{"isTrue":["${ok}"]}]}""");
    }

    [Theory]
    [InlineData("[1, 2]", "literal")]
    [InlineData("""{"a": 1, "b": 2}""", "exactly one key")]
    [InlineData("{}", "exactly one key")]
    [InlineData("\"${ticket\"", "closing")]
    [InlineData("\"a ${} b\"", "empty reference")]
    [InlineData("""{"gt": ["${a}", [1]]}""", "literal")]
    public void MalformedExpressionsDoNotRead(string json, string message)
    {
        var act = () => ExpressionJson.Parse(json);

        act.Should().Throw<JsonException>().WithMessage($"*{message}*");
    }

    [Fact]
    public void StringsAreLiteralUnlessTheyHoldAReference()
    {
        ExpressionJson.Parse("\"open\"").Should().BeOfType<LiteralExpression>().Which.Value.GetString().Should().Be("open");
        ExpressionJson.Parse("\"ticket.status\"").Should().BeOfType<LiteralExpression>("a plain string never names data");
        ExpressionJson.Parse("\"${ticket.status}\"").Should().Be(new PathExpression("ticket.status"));
        ExpressionJson.Parse("\"${item}\"").Should().Be(new ItemExpression(null));
        ExpressionJson.Parse("\"${item.price}\"").Should().Be(new ItemExpression("price"));
        ExpressionJson.Parse("\"$${x}\"").Should().BeOfType<LiteralExpression>().Which.Value.GetString().Should().Be("${x}");
        ExpressionJson.Parse("\"Hi ${name}!\"").Should().Be(new TextExpression(
            [Expression.Constant("Hi "), new PathExpression("name"), Expression.Constant("!")]));
    }

    [Fact]
    public void LiteralTextThatLooksLikeAReferenceIsEscapedWhenWritten()
    {
        var literal = Expression.Constant("${not a reference}");

        ExpressionJson.ToJson(literal).Should().Be("\"$${not a reference}\"");
        ExpressionJson.Parse(ExpressionJson.ToJson(literal)).Should().Be(literal);
    }

    [Fact]
    public void NumbersKeepTheirExactText()
    {
        var literal = (LiteralExpression)ExpressionJson.Parse("9007199254740993");

        literal.Value.GetRawText().Should().Be("9007199254740993");
        literal.Should().NotBe(ExpressionJson.Parse("9007199254740992"));
        ExpressionJson.Parse("1.0").Should().NotBe(ExpressionJson.Parse("1"), "a literal keeps the text it was written with");
    }

    [Fact]
    public void ExpressionsAreValues()
    {
        var first = ExpressionJson.Parse("""{"in": ["${kind}", {"literal": ["x", "y"]}]}""");
        var second = Expression.Operator("in",
            Expression.Path("kind"), Expression.Literal(JsonSerializer.SerializeToElement(new[] { "x", "y" })));

        second.Should().Be(first);
        second.GetHashCode().Should().Be(first.GetHashCode());
        first.ToString().Should().Be("""{"in":["${kind}",{"literal":["x","y"]}]}""");
    }

    [Fact]
    public void TheConverterServesSystemTextJson()
    {
        var expression = JsonSerializer.Deserialize<Expression>("""{"isTrue": "${ok}"}""");

        expression.Should().Be(Expression.Operator("isTrue", Expression.Path("ok")));
        JsonSerializer.Serialize(expression).Should().Be("""{"isTrue":["${ok}"]}""");
    }

    [Fact]
    public void ErrorCodesHaveTheirWireNames()
    {
        Enum.GetValues<ExpressionErrorCode>().Select(ExpressionErrors.Code).Should().Equal(
            "type_mismatch", "missing_value", "division_by_zero", "invalid_argument", "number_out_of_range",
            "limit_exceeded", "unknown_operator", "arity", "invalid_reference", "invalid_path");
        new ExpressionException(ExpressionErrorCode.LimitExceeded, "too deep", limit: ExpressionLimits.DepthName)
            .Message.Should().Be("limit_exceeded: too deep");
    }

    [Fact]
    public void LimitsHaveTheirDefaults()
    {
        var limits = ExpressionLimits.Default;

        limits.Depth.Should().Be(32);
        limits.Nodes.Should().Be(256);
        limits.SignificantDigits.Should().Be(1000);
        limits.ListLength.Should().Be(100_000);
        limits.EvaluationTime.Should().Be(TimeSpan.FromMilliseconds(100));
    }
}
