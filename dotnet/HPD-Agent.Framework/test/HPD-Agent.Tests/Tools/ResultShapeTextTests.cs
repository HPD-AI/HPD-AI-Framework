using System.Text.Json;
using HPD.Agent;
using Xunit;

namespace HPD.Agent.Tests.Tools;

/// <summary>Golden tests for the compact result-shape text rendered from a tool's return schema.</summary>
public sealed class ResultShapeTextTests
{
    private static string Render(string json, int maxDepth = ResultShapeText.DefaultMaxDepth, int maxChars = ResultShapeText.DefaultMaxChars)
    {
        using var document = JsonDocument.Parse(json);
        return ResultShapeText.Render(document.RootElement.Clone(), maxDepth, maxChars);
    }

    [Fact]
    public void NoSchema_RendersUnknown()
    {
        Assert.Equal("unknown", ResultShapeText.Render(null));
        Assert.Equal("unknown", ResultShapeText.Render(default(JsonElement)));
        Assert.Equal("unknown", Render("null"));
        Assert.Equal("Returns: unknown", ResultShapeText.DescriptionLine(null));
    }

    [Theory]
    [InlineData("""{}""", "unknown")]
    [InlineData("""true""", "unknown")]
    [InlineData("""false""", "unknown")]
    [InlineData("""{"description":"anything"}""", "unknown")]
    [InlineData("""{"type":"object"}""", "unknown")]
    [InlineData("""{"type":"object","properties":{}}""", "unknown")]
    [InlineData("""{"type":"object","additionalProperties":false}""", "unknown")]
    [InlineData("""{"type":"object","additionalProperties":true}""", "unknown")]
    [InlineData("""{"type":"array"}""", "unknown[]")]
    [InlineData("""{"type":"array","items":{}}""", "unknown[]")]
    public void Unknown(string schema, string expected) => Assert.Equal(expected, Render(schema));

    [Theory]
    [InlineData("""{"type":"string"}""", "string")]
    [InlineData("""{"type":"integer"}""", "integer")]
    [InlineData("""{"type":"number"}""", "number")]
    [InlineData("""{"type":"boolean"}""", "boolean")]
    [InlineData("""{"type":"null"}""", "null")]
    public void Primitives(string schema, string expected) => Assert.Equal(expected, Render(schema));

    [Theory]
    [InlineData("""{"type":"string","format":"date-time"}""", "datetime")]
    [InlineData("""{"type":"string","format":"uri"}""", "uri")]
    [InlineData("""{"type":"string","format":"uuid"}""", "uuid")]
    [InlineData("""{"type":"string","format":"date"}""", "date")]
    [InlineData("""{"type":"string","format":"email"}""", "email")]
    [InlineData("""{"type":"integer","format":"int32"}""", "integer")]
    [InlineData("""{"type":["string","null"],"format":"date-time"}""", "datetime | null")]
    public void Formats(string schema, string expected) => Assert.Equal(expected, Render(schema));

    [Fact]
    public void Object_KeepsPropertyOrder_AndProposalExample()
    {
        const string schema = """
            {"type":"object","properties":{
              "items":{"type":"array","items":{"type":"object","properties":{
                "id":{"type":"string"},"title":{"type":"string","description":"ignored"},"updated":{"type":"string","format":"date-time"}},
                "required":["id","title","updated"]}},
              "total":{"type":"integer"}},
             "required":["items","total"]}
            """;
        Assert.Equal("{ items: { id: string, title: string, updated: datetime }[], total: integer }", Render(schema));
    }

    [Fact]
    public void Object_PropertiesNotRequiredAreOptional()
    {
        Assert.Equal(
            "{ id: string, note?: string }",
            Render("""{"type":"object","properties":{"id":{"type":"string"},"note":{"type":"string"}},"required":["id"]}"""));
        // Without required, JSON Schema makes every property optional.
        Assert.Equal(
            "{ id?: string, note?: string }",
            Render("""{"type":"object","properties":{"id":{"type":"string"},"note":{"type":"string"}}}"""));
    }

    [Fact]
    public void OptionalAndNullable_AreIndependent()
    {
        const string schema = """
            {"type":"object","properties":{
              "a":{"type":"string"},
              "b":{"type":["string","null"]},
              "c":{"type":"string"},
              "d":{"anyOf":[{"type":"integer"},{"type":"null"}]},
              "e":{"type":"string","nullable":true}},
             "required":["a","b"]}
            """;
        Assert.Equal("{ a: string, b: string | null, c?: string, d?: integer | null, e?: string | null }", Render(schema));
    }

    [Fact]
    public void Object_QuotesNamesThatAreNotIdentifiers()
    {
        Assert.Equal(
            """{ next_cursor: string, "content-type": string, "2x": integer, "say \"hi\"": boolean }""",
            Render("""{"type":"object","properties":{"next_cursor":{"type":"string"},"content-type":{"type":"string"},"2x":{"type":"integer"},"say \"hi\"":{"type":"boolean"}},"required":["next_cursor","content-type","2x","say \"hi\""]}"""));
    }

    [Theory]
    [InlineData("""{"type":"object","additionalProperties":{"type":"integer"}}""", "{ [key]: integer }")]
    [InlineData("""{"additionalProperties":{"type":"array","items":{"type":"string"}}}""", "{ [key]: string[] }")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"}},"required":["a"],"additionalProperties":{"type":"number"}}""", "{ a: string, [key]: number }")]
    [InlineData("""{"type":["object","null"],"additionalProperties":{"type":"integer"}}""", "{ [key]: integer } | null")]
    public void FreeKeyMaps(string schema, string expected) => Assert.Equal(expected, Render(schema));

    [Theory]
    [InlineData("""{"type":"array","items":{"type":"string"}}""", "string[]")]
    [InlineData("""{"type":"array","items":{"type":"array","items":{"type":"integer"}}}""", "integer[][]")]
    [InlineData("""{"type":"array","items":{"anyOf":[{"type":"string"},{"type":"integer"}]}}""", "(string | integer)[]")]
    [InlineData("""{"type":"array","items":{"type":["string","null"]}}""", "(string | null)[]")]
    [InlineData("""{"type":["array","null"],"items":{"type":"string"}}""", "string[] | null")]
    [InlineData("""{"type":"array","prefixItems":[{"type":"string"},{"type":"number"}]}""", "(string | number)[]")]
    [InlineData("""{"type":"object","properties":{"rows":{"type":"array","items":{"type":"array","items":{"type":"object","properties":{"v":{"type":"number"}},"required":["v"]}}}},"required":["rows"]}""", "{ rows: { v: number }[][] }")]
    public void Arrays(string schema, string expected) => Assert.Equal(expected, Render(schema));

    [Theory]
    [InlineData("""{"anyOf":[{"type":"string"},{"type":"integer"}]}""", "string | integer")]
    [InlineData("""{"oneOf":[{"type":"object","properties":{"kind":{"const":"ok"},"count":{"type":"integer"}},"required":["kind","count"]},{"type":"object","properties":{"kind":{"const":"failed"},"reason":{"type":"string"}},"required":["kind","reason"]}]}""",
        """{ kind: "ok", count: integer } | { kind: "failed", reason: string }""")]
    [InlineData("""{"type":["string","integer"]}""", "string | integer")]
    [InlineData("""{"anyOf":[{"type":"string"},{"type":"string"}]}""", "string")]
    [InlineData("""{"anyOf":[{"anyOf":[{"type":"string"},{"type":"integer"}]},{"type":"integer"},{"type":"boolean"}]}""", "string | integer | boolean")]
    [InlineData("""{"allOf":[{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]},{"type":"object","properties":{"b":{"type":"integer"}}}]}""", "{ a: string, b?: integer }")]
    [InlineData("""{"allOf":[{"type":"string"}]}""", "string")]
    [InlineData("""{"allOf":[{"type":"string"},{"minLength":1}]}""", "string")]
    [InlineData("""{"allOf":[{"type":"string"},{"type":"integer"}]}""", "unknown")]
    [InlineData("""{"type":"string","allOf":[{"minLength":1}]}""", "string")]
    [InlineData("""{"type":"string","anyOf":[{"minLength":1},{"pattern":"^a"}]}""", "string")]
    [InlineData("""{"type":"object","properties":{"id":{"type":"string"}},"allOf":[{"required":["id"]}]}""", "{ id: string }")]
    [InlineData("""{"type":"object","properties":{"id":{"type":"string"},"email":{"type":"string"}},"anyOf":[{"required":["id"]},{"required":["email"]}]}""", "{ id?: string, email?: string }")]
    [InlineData("""{"type":"object","properties":{"id":{"type":"string"}},"allOf":[{"properties":{"n":{"type":"integer"}},"required":["n"]}]}""", "{ id?: string, n: integer }")]
    public void Unions(string schema, string expected) => Assert.Equal(expected, Render(schema));

    [Theory]
    [InlineData("""{"type":["string","null"]}""", "string | null")]
    [InlineData("""{"type":["null","integer"]}""", "integer | null")]
    [InlineData("""{"anyOf":[{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]},{"type":"null"}]}""", "{ a: string } | null")]
    [InlineData("""{"oneOf":[{"type":"null"},{"type":"string"},{"type":"integer"}]}""", "string | integer | null")]
    [InlineData("""{"type":["string","integer","null"]}""", "string | integer | null")]
    [InlineData("""{"anyOf":[{"type":["string","null"]},{"type":"null"}]}""", "string | null")]
    [InlineData("""{"type":"integer","nullable":true}""", "integer | null")]
    public void Nullability(string schema, string expected) => Assert.Equal(expected, Render(schema));

    [Theory]
    [InlineData("""{"type":"string","enum":["Low","crit"]}""", "\"Low\" | \"crit\"")]
    [InlineData("""{"type":["string","null"],"enum":["a","b",null]}""", "\"a\" | \"b\" | null")]
    [InlineData("""{"const":"ok"}""", "\"ok\"")]
    [InlineData("""{"enum":["ok"]}""", "\"ok\"")]
    [InlineData("""{"const":42}""", "42")]
    [InlineData("""{"type":"array","items":{"enum":["x","y"]}}""", "(\"x\" | \"y\")[]")]
    public void EnumeratedValues(string schema, string expected) => Assert.Equal(expected, Render(schema));

    [Fact]
    public void Definitions_AreNamedOnce_InFirstReferenceOrder()
    {
        const string schema = """
            {"type":"object","properties":{
              "owner":{"$ref":"#/$defs/User"},
              "issues":{"type":"array","items":{"$ref":"#/$defs/Issue"}},
              "reviewer":{"anyOf":[{"$ref":"#/$defs/User"},{"type":"null"}]}},
             "required":["owner","issues","reviewer"],
             "$defs":{
              "Issue":{"type":"object","properties":{"id":{"type":"string"},"author":{"$ref":"#/$defs/User"}},"required":["id","author"]},
              "User":{"type":"object","properties":{"login":{"type":"string"}},"required":["login"]}}}
            """;
        Assert.Equal(
            "{ owner: User, issues: Issue[], reviewer: User | null }; User = { login: string }; Issue = { id: string, author: User }",
            Render(schema));
    }

    [Fact]
    public void Definitions_RootReference()
    {
        Assert.Equal(
            "Issue[]; Issue = { id: string }",
            Render("""{"type":"array","items":{"$ref":"#/definitions/Issue"},"definitions":{"Issue":{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}}}"""));
    }

    [Fact]
    public void Definitions_RecursiveTerminate()
    {
        const string schema = """
            {"$ref":"#/$defs/Node","$defs":{"Node":{"type":"object","properties":{
              "name":{"type":"string"},"children":{"type":"array","items":{"$ref":"#/$defs/Node"}},
              "parent":{"anyOf":[{"$ref":"#/$defs/Node"},{"type":"null"}]}},"required":["name","children"]}}}
            """;
        Assert.Equal("Node; Node = { name: string, children: Node[], parent?: Node | null }", Render(schema));
    }

    [Fact]
    public void Definitions_GeneratedRecursiveRootIsNamed()
    {
        // The generator writes a recursive result's body at the root and again under $defs.
        const string schema = """
            {"type":"object","properties":{"name":{"type":"string"},"children":{"type":"array","items":{"$ref":"#/$defs/TreeNode"}}},"required":["name","children"],
             "$defs":{"TreeNode":{"type":"object","properties":{"name":{"type":"string"},"children":{"type":"array","items":{"$ref":"#/$defs/TreeNode"}}},"required":["name","children"]}}}
            """;
        Assert.Equal("TreeNode; TreeNode = { name: string, children: TreeNode[] }", Render(schema));
    }

    [Fact]
    public void LocalReferencesOutsideDefinitions_AreInlined_AndTerminate()
    {
        Assert.Equal(
            "{ a: { x: integer }, b: { x: integer } }",
            Render("""{"type":"object","properties":{"a":{"type":"object","properties":{"x":{"type":"integer"}},"required":["x"]},"b":{"$ref":"#/properties/a"}},"required":["a","b"]}"""));
        Assert.Equal(
            "{ next?: { next?: … } }",
            Render("""{"type":"object","properties":{"next":{"$ref":"#"}}}""", maxDepth: 3));
        Assert.Equal("unknown", Render("""{"$ref":"https://example.com/schema"}"""));
    }

    [Fact]
    public void DepthLimit_CutsOverDeepSubtrees()
    {
        const string schema = """
            {"type":"object","properties":{"id":{"type":"string"},"a":{"type":"object","properties":{"b":{"type":"object","properties":{"c":{"type":"string"}},"required":["c"]},"list":{"type":"array","items":{"type":"string"}}},"required":["b","list"]}},"required":["id","a"]}
            """;
        Assert.Equal("{ id: string, a: { b: { c: string }, list: string[] } }", Render(schema));
        Assert.Equal("{ id: string, a: { b: …, list: … } }", Render(schema, maxDepth: 2));
        Assert.Equal("{ id: string, a: … }", Render(schema, maxDepth: 1));
        Assert.Equal("…", Render(schema, maxDepth: 0));
    }

    [Fact]
    public void CharacterCap_EndsWithEllipsis_WithinCap()
    {
        var properties = string.Join(",", Enumerable.Range(0, 100).Select(static index => $"\"field{index}\":{{\"type\":\"string\"}}"));
        var required = string.Join(",", Enumerable.Range(0, 100).Select(static index => $"\"field{index}\""));
        var schema = "{\"type\":\"object\",\"properties\":{" + properties + "},\"required\":[" + required + "]}";

        var capped = Render(schema);
        Assert.Equal(ResultShapeText.DefaultMaxChars, capped.Length);
        Assert.EndsWith("…", capped, StringComparison.Ordinal);
        Assert.StartsWith("{ field0: string, field1: string", capped, StringComparison.Ordinal);

        Assert.Equal("{ field0: string, f…", Render(schema, maxChars: 20));
        Assert.Equal("…", Render(schema, maxChars: 1));
        Assert.Equal("string", Render("""{"type":"string"}""", maxChars: 6));
    }

    [Fact]
    public void Rendering_IsDeterministic()
    {
        const string schema = """
            {"type":"object","properties":{"z":{"$ref":"#/$defs/B"},"a":{"$ref":"#/$defs/A"},"m":{"type":["integer","null"]}},
             "required":["z","a","m"],
             "$defs":{"A":{"type":"object","properties":{"b":{"$ref":"#/$defs/B"}},"required":["b"]},"B":{"enum":["x","y"]}}}
            """;
        var first = Render(schema);
        Assert.Equal(first, Render(schema));
        Assert.Equal("""{ z: B, a: A, m: integer | null }; B = "x" | "y"; A = { b: B }""", first);
    }

    [Fact]
    public void DescriptionLine_PrefixesReturns()
    {
        using var document = JsonDocument.Parse("""{"type":"array","items":{"type":"string","format":"uri"}}""");
        Assert.Equal("Returns: uri[]", ResultShapeText.DescriptionLine(document.RootElement));
    }

    [Fact]
    public void SourceGeneratedTool_RendersItsReturnSchema()
    {
        var registryType = typeof(FieldOffloadHarness).Assembly.GetType("HPD.Agent.Generated.ToolHarnessRegistry")
            ?? throw new InvalidOperationException("ToolHarness registry was not generated.");
        var factories = (ToolHarnessFactory[])registryType.GetField("All")!.GetValue(null)!;
        var factory = factories.Single(candidate => candidate.ToolHarnessType == typeof(FieldOffloadHarness));
        var function = factory.CreateFunctions(new FieldOffloadHarness(), null, null)
            .OfType<HPDAIFunctionFactory.HPDAIFunction>()
            .Single();

        // An offloaded field publishes a content reference, so its declared shape is not promised.
        Assert.Equal("{ summary: string, evidence?: unknown }", ResultShapeText.Render(function.ReturnJsonSchema));
    }
}
