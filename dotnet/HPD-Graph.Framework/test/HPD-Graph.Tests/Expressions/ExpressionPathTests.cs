using System.Text.Json;
using FluentAssertions;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;
using HPD.Graph.Tests.Helpers;

namespace HPD.Graph.Tests.Expressions;

/// <summary>
/// The <c>${...}</c> grammar: paths (dotted names, <c>.0</c> and <c>[0]</c> indexes, <c>["quoted"]</c> names) and
/// references in strings. The cases mirror ToolGraph's (048), which shares this grammar.
/// </summary>
public class ExpressionPathTests
{
    [Theory]
    [InlineData("found")]
    [InlineData("found.items.0.id")]
    [InlineData("found.items[0].id")]
    [InlineData("found[0]")]
    [InlineData("found.items[2][3]")]
    [InlineData("found.meta[\"content-type\"]")]
    [InlineData("found[\"a\"][\"b\"].c")]
    [InlineData("found[\"a\\\"b\"]")]
    [InlineData("found[\"a\\\\b\"]")]
    [InlineData("found[\"a.b[0]\"]")]
    [InlineData("found[\"0\"]")]
    [InlineData("item.x.y")]
    [InlineData("[\"my-step\"].x")]
    [InlineData("next_cursor.x-y")]
    [InlineData("$nodes.plan.budget")]
    [InlineData("$input.limit")]
    public void ValidPathsParse(string text) =>
        ExpressionPath.TryParse(text, out _, out var error).Should().BeTrue(error);

    [Theory]
    [InlineData("")]
    [InlineData(".a")]
    [InlineData("a.")]
    [InlineData("a..b")]
    [InlineData("a.[0]")]
    [InlineData("[0].a")]
    [InlineData("a[]")]
    [InlineData("a[x]")]
    [InlineData("a[-1]")]
    [InlineData("a[0")]
    [InlineData("a[0]b")]
    [InlineData("a[\"x]")]
    [InlineData("a[\"\"]")]
    [InlineData("a[\"x\"")]
    [InlineData("a[\"x\\n\"]")]
    [InlineData("a[\"x\"]y")]
    [InlineData("a]b")]
    [InlineData("a.b\"c")]
    [InlineData("a{b}")]
    [InlineData("a[99999999999]")]
    public void InvalidPathsDoNotParse(string text)
    {
        ExpressionPath.TryParse(text, out _, out var error).Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
        var parse = () => ExpressionPath.Parse(text);
        parse.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.InvalidPath);
    }

    [Fact]
    public void ADottedNumberIsANameAndAnIndex_ABracketedNumberAnIndex_AQuotedNumberAName()
    {
        ExpressionPath.Parse("a.0").Segments[1].Should().Be(new PathSegment("0", 0, false));
        ExpressionPath.Parse("a[0]").Segments[1].Should().Be(new PathSegment(null, 0, false));
        ExpressionPath.Parse("a[\"0\"]").Segments[1].Should().Be(new PathSegment("0", null, true));
        ExpressionPath.Parse("a[\"a\\\"b\"]").Segments[1].Name.Should().Be("a\"b");
        ExpressionPath.Parse("a[\"a\\\\b\"]").Segments[1].Name.Should().Be("a\\b");
    }

    [Fact]
    public void ARelativePathMayStartWithAnIndexOrBeEmpty()
    {
        ExpressionPath.TryParseRelative("[0].id", out var path, out _).Should().BeTrue();
        path!.Segments[0].Should().Be(new PathSegment(null, 0, false));
        ExpressionPath.TryParseRelative("", out path, out _).Should().BeTrue();
        path!.Segments.Should().BeEmpty();
        ExpressionPath.TryParseRelative("a..b", out _, out _).Should().BeFalse();
    }

    // References in strings

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("found.items")]
    [InlineData("$")]
    [InlineData("$ {a}")]
    [InlineData("{a}")]
    [InlineData("cost: $5")]
    public void AStringWithoutAReferenceIsALiteral(string text) =>
        Read(text).Should().Be(Expression.Constant(text));

    [Theory]
    [InlineData("$${a}", "${a}")]
    [InlineData("$$${a}", "$${a}")]
    [InlineData("cost $${x} only", "cost ${x} only")]
    public void DollarDollarBraceIsALiteralDollarBrace(string text, string literal) =>
        Read(text).Should().Be(Expression.Constant(literal));

    [Fact]
    public void ExactlyOneReferenceIsTheReference_OtherwiseATemplate()
    {
        Read("${a.x}").Should().Be(Expression.Path("a.x"));
        Read("${a.x}${b.y}").Should().BeOfType<TextExpression>();
        Read(" ${a.x}").Should().BeOfType<TextExpression>();
        Read("${item}").Should().Be(Expression.Item());
        Read("${item.x[0]}").Should().Be(Expression.Item("x[0]"));
        Read("${item[0]}").Should().Be(Expression.Item("[0]"));
        Read("${[\"item\"].x}").Should().BeOfType<PathExpression>();
    }

    [Fact]
    public void BracesInsideAQuotedNameDoNotEndTheReference()
    {
        Read("${a[\"}\"]}").Should().Be(Expression.Path("a[\"}\"]"));
        Read("${a[\"x\\\"}\"]} and more").Should().BeOfType<TextExpression>()
            .Which.Parts[0].Should().Be(Expression.Path("a[\"x\\\"}\"]"));
    }

    [Theory]
    [InlineData("${a")]
    [InlineData("x ${a.b")]
    [InlineData("${}")]
    [InlineData("${  }")]
    [InlineData("${a[\"}]")]
    public void AMalformedReferenceIsInvalidReference(string text) =>
        ReadError(text).Should().Be(ExpressionErrorCode.InvalidReference);

    [Theory]
    [InlineData("${a${b}}")]
    [InlineData("${a..b}")]
    [InlineData("${[0]}")]
    [InlineData("${a[x]}")]
    [InlineData("text ${a.}")]
    public void ABadPathInsideAReferenceIsInvalidPath(string text) =>
        ReadError(text).Should().Be(ExpressionErrorCode.InvalidPath);

    [Theory]
    [InlineData("${a[\"}\"]}")]
    [InlineData("${meta[\"content-type\"]}")]
    [InlineData("${a[\"x\\\\y\"].b[2]}")]
    [InlineData("${item[0]}")]
    [InlineData("${item[\"a b\"]}")]
    [InlineData("n = ${n[0]}, $${not}")]
    public void ReferencesRoundTrip(string text)
    {
        var expression = Read(text);
        Read(JsonSerializer.Deserialize<string>(ExpressionJson.ToJson(expression))!).Should().Be(expression);
    }

    // Reading values

    private static readonly Dictionary<string, object> Data = new()
    {
        ["list"] = new[] { "zero", "one" },
        ["map"] = new Dictionary<string, object> { ["0"] = "key zero", ["a.b"] = "dotted", ["a\"b"] = "quoted", ["}"] = "brace" },
        ["json"] = JsonDocument.Parse("""{"rows": [{"id": 7}], "0": "json key zero"}""").RootElement.Clone(),
        ["$nodes"] = "an output named $nodes",
        ["item"] = "an output named item"
    };

    [Theory]
    [InlineData("list.1", "one")]
    [InlineData("list[1]", "one")]
    [InlineData("map.0", "key zero")]
    [InlineData("map[\"0\"]", "key zero")]
    [InlineData("map[\"a.b\"]", "dotted")]
    [InlineData("map[\"a\\\"b\"]", "quoted")]
    [InlineData("map[\"}\"]", "brace")]
    [InlineData("json.0", "json key zero")]
    [InlineData("[\"$nodes\"]", "an output named $nodes")]
    [InlineData("[\"item\"]", "an output named item")]
    public void PathsReadNamesAndIndexes(string path, string expected) =>
        Value(path).Should().Be(expected);

    [Fact]
    public void AnIndexReadsOnlyALists_AQuotedNameOnlyAnObject()
    {
        Value("json.rows[0].id").Should().Be(7m);
        Exists("map[0]").Should().BeFalse();
        Exists("list[\"0\"]").Should().BeFalse();
        Exists("list[2]").Should().BeFalse();
        Exists("map.a.b").Should().BeFalse();
    }

    [Fact]
    public void FieldNamesInOperatorsFollowTheGrammar()
    {
        Eval("""{"get": [{"literal": {"a": [1, {"b-c": 2}]}}, "a[1][\"b-c\"]"]}""").Should().Be(2m);
        ExpressionRegistry.BuiltIn.Check(Expr.Parse("""{"get": ["${map}", "a..b"]}"""))
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.InvalidPath);
        ExpressionRegistry.BuiltIn.Check(Expr.Parse("""{"sort": ["${list}", "a[x]"]}"""))
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.InvalidPath);
        ExpressionRegistry.BuiltIn.Check(Expr.Parse("""{"pick": ["${list}", {"literal": ["ok", "a."]}]}"""))
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.InvalidPath);
        var computed = () => Eval("""{"get": ["${map}", {"concat": ["a", ".."]}]}""");
        computed.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.InvalidPath);
    }

    [Fact]
    public void PickNestsBySegment() =>
        JsonSerializer.Serialize(Eval("""{"pick": [{"literal": {"a": {"b-c": 1, "d": 2}}}, {"literal": ["a[\"b-c\"]"]}]}""")
            as Dictionary<string, object?>).Should().Be("""{"a":{"b-c":1}}""");

    private static Expression Read(string text) =>
        ExpressionJson.Parse(JsonSerializer.Serialize(text));

    private static ExpressionErrorCode ReadError(string text)
    {
        var read = () => Read(text);
        var thrown = read.Should().Throw<JsonException>().Which;
        thrown.Message.Should().Contain(((ExpressionException)thrown.InnerException!).CodeName);
        return ((ExpressionException)thrown.InnerException!).Code;
    }

    private static object? Eval(string json) =>
        Normalize(ExpressionEvaluator.Evaluate(Expr.Parse(json), new ExpressionScope { Outputs = Data }));

    private static object? Value(string path) =>
        Normalize(ExpressionEvaluator.Evaluate(Expression.Path(path), new ExpressionScope { Outputs = Data }));

    private static bool Exists(string path) =>
        Expr.Holds(Expr.Op("exists", Expr.P(path)), Data);

    private static object? Normalize(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.String } text => text.GetString(),
        JsonElement { ValueKind: JsonValueKind.Number } number => number.GetDecimal(),
        ExactNumber number => decimal.Parse(number.ToString(), System.Globalization.CultureInfo.InvariantCulture),
        _ => value
    };
}
