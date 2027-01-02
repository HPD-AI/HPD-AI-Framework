using System.Text.Json;

namespace HPD.Agent.Tests.Tools;

/// <summary>An input schema as short text, the small schema a tool is sent with, and the shape a refused call is answered with (065).</summary>
public sealed class InputSchemaTextTests
{
    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string Render(string schema) => InputSchemaText.Render(Json(schema));

    [Theory]
    [InlineData("""{"type":"object","properties":{"id":{"type":"string"},"on":{"type":["boolean","null"]}},"required":["id"]}""", "{ id: string, on?: boolean | null }")]
    [InlineData("""{"type":"array","items":{"type":"string","enum":["a","b"]}}""", "(\"a\" | \"b\")[]")]
    [InlineData("""{"type":"object","additionalProperties":{"type":"number"}}""", "{ [key]: number }")]
    [InlineData("""{"type":"string","format":"date-time"}""", "datetime")]
    [InlineData("""{"anyOf":[{"type":"string"},{"type":"integer"},{"type":"null"}]}""", "string | integer | null")]
    [InlineData("""{"type":"object"}""", "{}")]
    [InlineData("{}", "unknown")]
    [InlineData("true", "unknown")]
    [InlineData("""{"type":[1,"string"]}""", "string")]
    public void Shapes(string schema, string expected) => Assert.Equal(expected, Render(schema));

    [Theory]
    [InlineData("\"type\":\"integer\",\"minimum\":1,\"maximum\":20", "integer /* 1 to 20 */")]
    [InlineData("\"type\":\"integer\",\"minimum\":0", "integer /* at least 0 */")]
    [InlineData("\"type\":\"number\",\"exclusiveMinimum\":0,\"maximum\":1", "number /* at most 1; more than 0 */")]
    [InlineData("\"type\":\"string\",\"minLength\":1,\"maxLength\":9", "string /* 1 to 9 characters */")]
    [InlineData("\"type\":\"string\",\"pattern\":\"^e[0-9]+$\"", "string /* matches ^e[0-9]+$ */")]
    [InlineData("\"type\":\"array\",\"items\":{\"type\":\"string\"},\"minItems\":1,\"maxItems\":8,\"uniqueItems\":true", "string[] /* 1 to 8 items; no duplicates */")]
    [InlineData("\"type\":\"integer\",\"default\":5,\"description\":\"How many.\"", "integer /* default 5; How many. */")]
    [InlineData("\"type\":[\"integer\",\"null\"],\"default\":null", "integer | null")]
    [InlineData("\"type\":\"string\",\"description\":\"Ends */ here\\nand goes on.\"", "string /* Ends * / here and goes on. */")]
    public void LimitsDefaultsAndNotes(string field, string expected) =>
        Assert.Equal("{ x: " + expected + " }", Render("{\"type\":\"object\",\"properties\":{\"x\":{" + field + "}},\"required\":[\"x\"]}"));

    private const string Steps = """
        {"type":"object","properties":{"steps":{"type":"array","minItems":1,"items":{"oneOf":[
          {"type":"object","properties":{"step":{"type":"string","const":"press"},"find":{"type":["object","null"],"properties":{"name":{"type":"string","description":"The name."},"nth":{"type":"integer"}},"description":"A query."}},"required":["step"],"additionalProperties":false},
          {"type":"object","properties":{"step":{"type":"string","const":"check"},"find":{"type":["object","null"],"properties":{"name":{"type":"string","description":"The name."},"nth":{"type":"integer"}},"description":"A query."}},"required":["step"],"additionalProperties":false},
          {"type":"object","properties":{"step":{"type":"string","const":"type"},"find":{"type":["object","null"],"properties":{"name":{"type":"string","description":"The name."},"nth":{"type":"integer"}},"description":"A query."},"text":{"type":"string","description":"The text."}},"required":["step","text"],"additionalProperties":false}
        ]}}},"required":["steps"]}
        """;

    [Fact]
    public void RepeatedShapesAreNamed_CasesWithTheSameFieldsAreOne_AndANoteIsWrittenOnce() =>
        Assert.Equal(
            "{ steps: ({ step: \"press\" | \"check\", find?: Find | null /* A query. */ } | { step: \"type\", find?: Find | null, text: string /* The text. */ })[] /* at least 1 items */ }\n" +
            "Find = { name?: string /* The name. */, nth?: integer }",
            Render(Steps));

    [Fact]
    public void WhatACaseIsFor_IsSaidAtItsLiteral_AndDoesNotKeepCasesApart() =>
        Assert.Equal(
            "{ k: \"a\" /* Does a. */ | \"b\" /* Does b. */, v?: string } | { k: \"c\" /* Does c. */ }",
            Render("""{"oneOf":[{"type":"object","description":"Does a.","properties":{"k":{"const":"a"},"v":{"type":"string"}},"required":["k"]},{"type":"object","description":"Does b.","properties":{"k":{"const":"b"},"v":{"type":"string"}},"required":["k"]},{"type":"object","description":"Does c.","properties":{"k":{"const":"c"}},"required":["k"]}]}"""));

    [Fact]
    public void Expected_DropsItsComments_WhenItWouldBeLong()
    {
        var schema = Json("{\"type\":\"object\",\"properties\":{\"p\":{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"string\",\"description\":\"" + new string('d', 1300) + "\"},\"b\":{\"type\":\"integer\"}}}}}");
        Assert.Equal("{ a?: string, b?: integer }", InputSchemaText.Expected(schema, Json("""{"p":{"c":1}}"""), "p.c"));
    }

    [Fact]
    public void CasesThatDifferInANoteStayApart() =>
        Assert.Equal(
            "{ k: \"a\", v?: string /* For a. */ } | { k: \"b\", v?: string /* For b. */ }",
            Render("""{"oneOf":[{"type":"object","properties":{"k":{"const":"a"},"v":{"type":"string","description":"For a."}},"required":["k"]},{"type":"object","properties":{"k":{"const":"b"},"v":{"type":"string","description":"For b."}},"required":["k"]}]}"""));

    [Fact]
    public void DefinitionsKeepTheirNames_AndRecursionEnds() =>
        Assert.Equal(
            "{ root: Node }\nNode = { id: string, children?: Node[] } /* One node. */",
            Render("""{"type":"object","properties":{"root":{"$ref":"#/$defs/Node"}},"required":["root"],"$defs":{"Node":{"type":"object","description":"One node.","properties":{"id":{"type":"string"},"children":{"type":"array","items":{"$ref":"#/$defs/Node"}}},"required":["id"]}}}"""));

    [Theory]
    [InlineData("""{"$defs":{"N":{"type":"object","properties":{"next":{"allOf":[{"$ref":"#/$defs/N"}]}}}},"$ref":"#/$defs/N"}""")]
    [InlineData("""{"$defs":{"N":{"type":"object","properties":{"next":{"allOf":[{"$ref":"#/$defs/N"},{"properties":{"x":{"type":"string"}}}]}}}},"$ref":"#/$defs/N"}""")]
    [InlineData("""{"$defs":{"N":{"anyOf":[{"$ref":"#/$defs/N"},{"type":"object","properties":{"a":{"$ref":"#/$defs/N"}}}]}},"$ref":"#/$defs/N"}""")]
    [InlineData("""{"type":"object","properties":{"self":{"$ref":"#"}}}""")]
    [InlineData("""{"type":"object","properties":{"gone":{"$ref":"#/$defs/Missing"},"far":{"$ref":"https://example.com/s"}}}""")]
    public void ShapesThatHoldThemselvesOrPointNowhere_StillRender(string schema)
    {
        var root = Json(schema);
        Assert.NotEmpty(InputSchemaText.Render(root));
        var wrapped = Json("{\"type\":\"object\",\"properties\":{\"p\":" + schema.Replace("\"#/$defs/", "\"#/properties/p/$defs/", StringComparison.Ordinal) + "}}");
        Assert.NotNull(InputSchemaText.Shown(wrapped, InputSchemaMode.Hidden));
        InputSchemaText.Expected(wrapped, Json("""{"p":{"next":{"next":{"a":1}},"a":{"a":{}}}}"""), "p.next.next.a");
        InputSchemaText.Expected(wrapped, Json("""{"p":{"a":{"a":{}}}}"""), "p.a.a.a");
    }

    [Fact]
    public void AllOf_IsOneShape() =>
        Assert.Equal("{ b?: integer, a: string }",
            Render("""{"allOf":[{"$ref":"#/$defs/A"},{"required":["a"]}],"properties":{"b":{"type":"integer"}},"$defs":{"A":{"type":"object","properties":{"a":{"type":"string"}}}}}"""));

    // ── The schema that is sent ──────────────────────────────────────────────

    [Fact]
    public void Compact_KeepsScalars_AndSaysTheRestInTheField()
    {
        var schema = Json("{\"type\":\"object\",\"properties\":{\"mode\":{\"type\":\"string\",\"description\":\"How.\"},\"request\":" + Steps.TrimEnd()[..^1] + ",\"description\":\"What to do.\"}},\"required\":[\"request\"],\"additionalProperties\":false}");
        var shown = InputSchemaText.Shown(schema, InputSchemaMode.Compact)!.Value;

        Assert.Equal("""{"type":"string","description":"How."}""", shown.GetProperty("properties").GetProperty("mode").GetRawText());
        var request = shown.GetProperty("properties").GetProperty("request");
        Assert.Equal(["type", "description"], request.EnumerateObject().Select(static member => member.Name));
        Assert.Equal("object", request.GetProperty("type").GetString());
        Assert.Equal("What to do.\n" + Render(Steps), request.GetProperty("description").GetString());
        Assert.Equal("""["request"]""", shown.GetProperty("required").GetRawText());
        Assert.False(shown.GetProperty("additionalProperties").GetBoolean());
        Assert.True(shown.GetRawText().Length < schema.GetRawText().Length);
    }

    [Fact]
    public void Hidden_KeepsTheTopLevelFieldsAndTheirOwnNotes()
    {
        var schema = Json("""{"type":"object","properties":{"steps":{"type":"array","description":"The steps.","items":{"$ref":"#/$defs/S"}},"maybe":{"anyOf":[{"$ref":"#/$defs/S"},{"type":"null"}]},"n":{"type":"integer"}},"required":["steps"],"$defs":{"S":{"type":"object","properties":{"a":{"type":"string"}}}}}""");
        Assert.Equal(
            """{"type":"object","properties":{"steps":{"type":"array","items":{"type":"object"},"description":"The steps."},"maybe":{"type":["object","null"]},"n":{"type":"integer"}},"required":["steps"]}""",
            InputSchemaText.Shown(schema, InputSchemaMode.Hidden)!.Value.GetRawText());
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{"id":{"type":"string"},"tags":{"type":"array","items":{"type":"string"}}}}""", InputSchemaMode.Hidden)] // nothing below the top level
    [InlineData("""{"type":"object","properties":{"p":{"type":"object","properties":{"a":{"type":"string","pattern":"x"}}}}}""", InputSchemaMode.Full)]
    [InlineData("""{"oneOf":[{"type":"object","properties":{"p":{"type":"object","properties":{}}}}],"properties":{"p":{"type":"object","properties":{}}}}""", InputSchemaMode.Hidden)] // a union of argument lists
    [InlineData("""{"properties":{"p":{"properties":{"a":{}}}}}""", InputSchemaMode.Compact)] // the text would be longer
    [InlineData("{}", InputSchemaMode.Compact)]
    [InlineData("true", InputSchemaMode.Hidden)]
    public void OtherwiseTheToolsOwnSchemaIsSent(string schema, InputSchemaMode mode) =>
        Assert.Null(InputSchemaText.Shown(Json(schema), mode));

    [Fact]
    public void Full_DescribesARepeatedFieldOnce_AndKeepsItsContract()
    {
        var note = new string('n', 1500);
        var where = "{\"type\":\"object\",\"description\":\"" + note + "\",\"properties\":{\"description\":{\"type\":\"string\",\"description\":\"A field of this name.\"},\"id\":{\"type\":\"string\",\"default\":{\"description\":\"kept\"}}},\"required\":[\"id\"]}";
        string With(string at, string to) => "{\"type\":\"object\",\"properties\":{\"a\":{\"type\":\"object\",\"properties\":{\"at\":" + where + "}},\"b\":{\"type\":\"object\",\"properties\":{\"at\":" + at + "}},\"c\":{\"type\":\"object\",\"properties\":{\"at\":" + at + ",\"to\":" + to + "}}}}";
        const string Bare = """{"type":"object","properties":{"description":{"type":"string"},"id":{"type":"string","default":{"description":"kept"}}},"required":["id"]}""";

        // "to" is another field: it keeps its own description, and what it holds was described before.
        var held = where.Replace(",\"description\":\"A field of this name.\"", string.Empty, StringComparison.Ordinal);
        Assert.Equal(With(Bare, held), InputSchemaText.DescribedOnce(Json(With(where, where)))!.Value.GetRawText());
        Assert.Null(InputSchemaText.DescribedOnce(default)); // declared without a schema
        Assert.Null(InputSchemaText.DescribedOnce(Json("{\"type\":\"object\",\"properties\":{\"at\":" + where + "}}"))); // nothing repeats: the tool's own schema
        Assert.Null(InputSchemaText.DescribedOnce(Json(Steps)));
    }

    // ── What a refused call is answered with ─────────────────────────────────

    [Theory]
    [InlineData("""{"steps":[{"step":"press","text":"x"}]}""", "steps[0].text", "{ step: \"press\", find?: { name?: string /* The name. */, nth?: integer } | null /* A query. */ }")]
    [InlineData("""{"steps":[{"step":"press"},{"step":"type"}]}""", "steps[1].text", "{ step: \"type\", find?: { name?: string /* The name. */, nth?: integer } | null /* A query. */, text: string /* The text. */ }")]
    [InlineData("""{"steps":[{"step":"press","find":{"label":"x"}}]}""", "steps[0].find.label", "{ name?: string /* The name. */, nth?: integer }")]
    [InlineData("""{"steps":[{"step":"jump"}]}""", "steps[0].step", null)] // the refusal itself names the cases
    [InlineData("""{"steps":[{"text":"x"}]}""", "steps[0].step", "{ step: \"press\" | \"check\" | \"type\", ... }")]
    [InlineData("""{"steps":[{"step":"press"}]}""", "elsewhere.deep.x", null)]
    [InlineData("""{"steps":[]}""", "steps[x].y", null)]
    [InlineData("""{"steps":[]}""", "", null)]
    public void Expected_IsTheShapeThatHoldsTheField(string arguments, string path, string? expected) =>
        Assert.Equal(expected, InputSchemaText.Expected(Json(Steps), Json(arguments), path));

    [Fact]
    public void Expected_ReadsThroughAnInvocationEnvelope() =>
        Assert.StartsWith("{ step: \"press\"", InputSchemaText.Expected(
            Json("{\"type\":\"object\",\"properties\":{\"arguments\":" + Steps + "}}"), Json("""{"steps":[{"step":"press","text":"x"}]}"""), "steps[0].text", enveloped: true), StringComparison.Ordinal);
}
