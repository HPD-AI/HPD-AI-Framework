using System.Text.Json;
using HPD.Agent.ToolGraph;

namespace HPD.Agent.Tests.ToolGraph;

public sealed class ToolGraphLiteralTests
{
    private static ToolGraphIssue? Assign(string literal, string schema)
    {
        using var value = JsonDocument.Parse(literal);
        using var shape = JsonDocument.Parse(schema);
        var ok = ToolGraphLiteralChecker.IsAssignable(value.RootElement, SchemaCursor.Create(shape.RootElement.Clone()), out var issue);
        Assert.Equal(issue is null, ok);
        return issue;
    }

    [Theory]
    [InlineData("\"a\"", """{"type":"string"}""")]
    [InlineData("3", """{"type":"integer"}""")]
    [InlineData("3.0", """{"type":"integer"}""")]
    [InlineData("3", """{"type":"number"}""")]
    [InlineData("3.5", """{"type":"number"}""")]
    [InlineData("true", """{"type":"boolean"}""")]
    [InlineData("null", """{"type":["string","null"]}""")]
    [InlineData("null", """{"anyOf":[{"type":"null"},{"type":"string"}]}""")]
    [InlineData("\"a\"", """{"type":["string","null"]}""")]
    [InlineData("\"a\"", """{"enum":["a","b"]}""")]
    [InlineData("\"a\"", """{"type":"string","enum":["a","b"]}""")]
    [InlineData("\"ok\"", """{"const":"ok"}""")]
    [InlineData("{\"a\":1}", """{"type":"object","properties":{"a":{"type":"integer"}},"required":["a"]}""")]
    [InlineData("[1,2]", """{"type":"array","items":{"type":"integer"}}""")]
    [InlineData("[]", """{"type":"array","items":{"type":"integer"}}""")]
    [InlineData("{\"x\":1,\"y\":2}", """{"type":"object","additionalProperties":{"type":"integer"}}""")]
    [InlineData("{\"a\":[{\"b\":\"x\"}]}", """{"type":"object","properties":{"a":{"type":"array","items":{"$ref":"#/$defs/B"}}},"$defs":{"B":{"type":"object","properties":{"b":{"type":"string"}},"required":["b"]}}}""")]
    [InlineData("{\"kind\":\"failed\",\"reason\":\"r\"}", """{"oneOf":[{"type":"object","properties":{"kind":{"const":"ok"}},"required":["kind"]},{"type":"object","properties":{"kind":{"const":"failed"},"reason":{"type":"string"}},"required":["kind"]}]}""")]
    [InlineData("{\"anything\":[1,\"x\"]}", """{"type":"object","properties":{"anything":{}}}""")]
    [InlineData("[1,\"x\",null]", "{}")]
    [InlineData("\"x\"", "true")]
    public void Assignable(string literal, string schema) => Assert.Null(Assign(literal, schema));

    [Theory]
    [InlineData("\"a\"", """{"type":"integer"}""", "text, but integer is expected", "integer")]
    [InlineData("3", """{"type":"string"}""", "an integer, but string is expected", "string")]
    [InlineData("3.5", """{"type":"integer"}""", "a number, but integer is expected", "integer")]
    [InlineData("true", """{"type":"number"}""", "a boolean, but number is expected", "number")]
    [InlineData("null", """{"type":"string"}""", "null, but string is expected", "string")]
    [InlineData("\"3\"", """{"type":"number"}""", "text", "number")]
    [InlineData("[1]", """{"type":"string"}""", "a list", "string")]
    [InlineData("{}", """{"type":["string","null"]}""", "an object", "string | null")]
    [InlineData("\"c\"", """{"enum":["a","b"]}""", "not one of the allowed values: \"a\", \"b\"", "\"a\", \"b\"")]
    [InlineData("\"c\"", """{"type":"string","enum":["a","b"]}""", "not one of the allowed values", "\"a\", \"b\"")]
    [InlineData("null", """{"enum":["a","b"]}""", "null", "\"a\" | \"b\"")]
    [InlineData("\"bad\"", """{"const":"ok"}""", "must be \"ok\"", "\"ok\"")]
    public void NotAssignable(string literal, string schema, string messageFragment, string expected)
    {
        var issue = Assign(literal, schema);
        Assert.NotNull(issue);
        Assert.Equal("type_mismatch", issue.Code);
        Assert.Contains(messageFragment, issue.Message, StringComparison.Ordinal);
        Assert.Equal(expected, issue.Expected);
    }

    [Fact]
    public void RequiredPropertiesAndClosedObjects()
    {
        const string schema = """{"type":"object","properties":{"a":{"type":"integer"},"b":{"type":"string"}},"required":["a"],"additionalProperties":false}""";
        Assert.Contains("missing the required property 'a'", Assign("{\"b\":\"x\"}", schema)!.Message, StringComparison.Ordinal);
        Assert.Contains("'c' is not a property", Assign("{\"a\":1,\"c\":1}", schema)!.Message, StringComparison.Ordinal);
        Assert.Null(Assign("{\"a\":1}", schema));
    }

    [Fact]
    public void NestedMismatchesNameThePath()
    {
        const string schema = """{"type":"object","properties":{"a":{"type":"array","items":{"type":"object","properties":{"n":{"type":"integer"}}}}}}""";
        var issue = Assign("{\"a\":[{\"n\":1},{\"n\":\"x\"}]}", schema)!;
        Assert.Contains("'a[1].n'", issue.Message, StringComparison.Ordinal);
        Assert.Equal("integer", issue.Expected);

        var items = Assign("[1,\"x\"]", """{"type":"array","items":{"type":"integer"}}""")!;
        Assert.Contains("'[1]'", items.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnionsReportEveryAcceptedType()
    {
        var issue = Assign("true", """{"anyOf":[{"type":"string"},{"type":"integer"}]}""")!;
        Assert.Equal("string | integer", issue.Expected);
        var nullable = Assign("true", """{"anyOf":[{"type":"null"},{"type":"integer"}]}""")!;
        Assert.Equal("integer | null", nullable.Expected);
    }

    [Fact]
    public void Cursors_FromASubSchemaKeepTheRootDefinitions()
    {
        using var document = JsonDocument.Parse("""{"type":"object","properties":{"p":{"$ref":"#/$defs/P"}},"$defs":{"P":{"type":"object","properties":{"q":{"$ref":"#/$defs/Q"}}},"Q":{"enum":["x","y"]}}}""");
        var p = SchemaCursor.Create(document.RootElement).Property("p")!;
        using var good = JsonDocument.Parse("""{"q":"x"}""");
        using var bad = JsonDocument.Parse("""{"q":"z"}""");
        Assert.True(ToolGraphLiteralChecker.IsAssignable(good.RootElement, p, out _));
        Assert.False(ToolGraphLiteralChecker.IsAssignable(bad.RootElement, p, out var issue));
        Assert.Contains("'q'", issue!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownShape_AcceptsAnyLiteral()
    {
        using var value = JsonDocument.Parse("""{"a":1}""");
        Assert.True(ToolGraphLiteralChecker.IsAssignable(value.RootElement, SchemaCursor.Unknown, out _));
    }
}
