using System.Text.Json;
using HPD.Agent.ToolGraph;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Agent.Tests.ToolGraph;

public sealed class SchemaCursorTests
{
    private const string Schema = """
        {
          "type": "object",
          "required": ["total", "items"],
          "properties": {
            "total": { "type": "integer" },
            "status": { "enum": ["open", "closed"] },
            "note": { "type": ["string", "null"] },
            "owner": { "anyOf": [ { "type": "null" }, { "$ref": "#/$defs/User" } ] },
            "items": { "type": "array", "items": { "$ref": "#/$defs/Issue" } },
            "counts": { "type": "object", "additionalProperties": { "type": "integer" } },
            "meta": { "type": "object", "properties": { "content-type": { "type": "string" } }, "additionalProperties": false },
            "raw": {},
            "anything": true,
            "loose": { "type": "object" },
            "tuple": { "type": "array" },
            "result": { "oneOf": [
              { "type": "object", "properties": { "kind": { "const": "ok" }, "count": { "type": "integer" } }, "required": ["kind"], "additionalProperties": false },
              { "type": "object", "properties": { "kind": { "const": "failed" }, "reason": { "type": "string" } }, "required": ["kind"], "additionalProperties": false } ] },
            "tree": { "$ref": "#/$defs/Node" }
          },
          "additionalProperties": false,
          "$defs": {
            "User": { "type": "object", "properties": { "login": { "type": "string" } }, "required": ["login"], "additionalProperties": false },
            "Issue": { "type": "object", "properties": { "id": { "type": "string" }, "assignee": { "$ref": "#/$defs/User" }, "labels": { "type": "array", "items": { "type": "string" } } }, "additionalProperties": false },
            "Node": { "type": "object", "properties": { "name": { "type": "string" }, "children": { "type": "array", "items": { "$ref": "#/$defs/Node" } } }, "additionalProperties": false }
          }
        }
        """;

    private static SchemaCursor Root() => SchemaCursor.Create(JsonDocument.Parse(Schema).RootElement.Clone());

    private static ToolGraphPathCheck Check(string path, SchemaCursor? start = null)
    {
        Assert.True(ToolGraphPath.TryParse("s." + path, out var parsed, out var issue), issue?.Message);
        return ToolGraphPathChecker.Check(start ?? Root(), parsed!);
    }

    private static ToolGraphPathCheck CheckWhole(SchemaCursor start, string scope = "s")
    {
        Assert.True(ToolGraphPath.TryParse(scope, out var parsed, out _));
        return ToolGraphPathChecker.Check(start, parsed!);
    }

    [Theory]
    [InlineData("total")]
    [InlineData("status")]
    [InlineData("note")]
    [InlineData("items")]
    [InlineData("items.0.id")]
    [InlineData("items[3].assignee.login")]
    [InlineData("items.0.labels[1]")]
    [InlineData("counts.bug")]
    [InlineData("counts[\"a-b\"]")]
    [InlineData("meta[\"content-type\"]")]
    [InlineData("owner.login")]
    [InlineData("result.kind")]
    [InlineData("result.count")]
    [InlineData("result.reason")]
    [InlineData("tree.children[0].children[1].name")]
    public void Paths_ResolveThroughObjectsListsMapsUnionsAndRefs(string path) =>
        Assert.True(Check(path).IsValid, Check(path).Issue?.Message);

    [Theory]
    [InlineData("nope", "has no field 'nope'")]
    [InlineData("items.id", "is a list")]
    [InlineData("total.x", "has no fields")]
    [InlineData("total[0]", "is not a list")]
    [InlineData("items[0].url", "has no field 'url'")]
    [InlineData("meta.other", "has no field 'other'")]
    [InlineData("result.detail", "has no field 'detail'")]
    [InlineData("tree.children[0].title", "has no field 'title'")]
    [InlineData("status.x", "has no fields")]
    public void BadPaths_AreInvalidPath(string path, string fragment)
    {
        var check = Check(path);
        Assert.Equal(ToolGraphPathState.Invalid, check.State);
        Assert.Equal("invalid_path", check.Issue!.Code);
        Assert.Contains(fragment, check.Issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DefinitionsSurviveIntoSubCursors()
    {
        var items = Root().Property("items")!;
        var issue = items.Item(0)!;
        Assert.True(issue.IsObject);
        var assignee = issue.Property("assignee")!;
        Assert.Equal(["login"], assignee.PropertyNames);
        Assert.Equal("string", ToolGraphLiteralChecker.Describe(assignee.Property("login")!));

        var node = Root().Property("tree")!;
        var deep = node.Property("children")!.Items()!.Property("children")!.Items()!.Property("children")!.Items()!;
        Assert.Equal(["children", "name"], deep.PropertyNames);

        // A path checked from a sub-cursor resolves refs against the root definitions.
        Assert.True(ToolGraphPath.TryParse("x.assignee.login", out var path, out _));
        Assert.True(ToolGraphPathChecker.Check(issue, path!).IsValid);
    }

    [Fact]
    public void Unions_AreValidWhenValidInOneBranchAndNullBranchesAreNotCandidates()
    {
        var owner = Root().Property("owner")!;
        Assert.True(owner.AllowsNull);
        Assert.Single(owner.Schemas);
        Assert.True(owner.IsObject);
        Assert.False(Root().Property("total")!.AllowsNull);
        Assert.True(Root().Property("note")!.AllowsNull);

        var result = Root().Property("result")!;
        Assert.Equal(2, result.Schemas.Count);
        Assert.Equal(["count", "kind", "reason"], result.PropertyNames);
        Assert.Equal(2, Root().Property("result")!.Property("kind")!.Schemas.Count);
    }

    [Fact]
    public void MapsAndListsExposeTheirValueShape()
    {
        Assert.Equal("integer", ToolGraphLiteralChecker.Describe(Root().Property("counts")!.AdditionalProperties()!));
        Assert.Null(Root().Property("meta")!.AdditionalProperties());
        Assert.Equal("integer", ToolGraphLiteralChecker.Describe(Root().Property("counts")!.Property("anything")!));
        Assert.Equal("string", ToolGraphLiteralChecker.Describe(Root().Property("items")!.Items()!.Property("id")!));
        Assert.Null(Root().Property("total")!.Items());
    }

    [Fact]
    public void Enums_AreDescribedByTheirValues() =>
        Assert.Equal("\"open\" | \"closed\"", ToolGraphLiteralChecker.Describe(Root().Property("status")!));

    [Theory]
    [InlineData("raw")]
    [InlineData("anything")]
    [InlineData("loose")]
    [InlineData("tuple")]
    [InlineData("loose.whatever")]
    [InlineData("tuple.0")]
    public void UnconstrainedShapes_AreUnknownButWholeValuesAndTheFirstOpenStepAreValid(string path)
    {
        var check = Check(path);
        Assert.True(check.IsValid, check.Issue?.Message);
    }

    [Theory]
    [InlineData("raw.x")]
    [InlineData("anything[0]")]
    [InlineData("loose.a.b")]
    [InlineData("tuple.0.x")]
    public void PathsInsideAnUnknownShape_AreUnknownShape(string path)
    {
        var check = Check(path);
        Assert.Equal(ToolGraphPathState.Invalid, check.State);
        Assert.Equal("unknown_shape", check.Issue!.Code);
        Assert.Contains("next turn", check.Issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolWithoutAShape_AllowsTheWholeValueOnly()
    {
        var whole = CheckWhole(SchemaCursor.Unknown, "raw");
        Assert.True(whole.IsValid);
        Assert.True(whole.Cursor!.IsUnknown);

        Assert.True(ToolGraphPath.TryParse("raw.x", out var deeper, out _));
        var check = ToolGraphPathChecker.Check(SchemaCursor.Unknown, deeper!);
        Assert.Equal("unknown_shape", check.Issue!.Code);
        Assert.Contains("'raw'", check.Issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WalkReportsUnknownWithoutAnError()
    {
        Assert.True(ToolGraphPath.TryParseRelative("raw.x.y", out var path, out _));
        Assert.Equal(ToolGraphPathState.Unknown, ToolGraphPathChecker.Walk(Root(), path!.Segments, path.Text, string.Empty).State);
    }

    [Fact]
    public void ARefLoopWithoutAShape_Throws()
    {
        var schema = JsonDocument.Parse("""{"$ref":"#/$defs/A","$defs":{"A":{"$ref":"#/$defs/A"}}}""").RootElement;
        Assert.Throws<InvalidOperationException>(() => SchemaCursor.Create(schema));
    }

    [Theory]
    [InlineData("total", ExpressionTypes.Number)]
    [InlineData("status", ExpressionTypes.Text)]
    [InlineData("note", ExpressionTypes.Text | ExpressionTypes.Null)]
    [InlineData("owner", ExpressionTypes.Object | ExpressionTypes.Null)]
    [InlineData("items", ExpressionTypes.List)]
    [InlineData("counts", ExpressionTypes.Object)]
    [InlineData("raw", ExpressionTypes.Any)]
    [InlineData("anything", ExpressionTypes.Any)]
    [InlineData("result", ExpressionTypes.Object)]
    public void Types_MapASchemaToExpressionTypes(string property, ExpressionTypes expected) =>
        Assert.Equal(expected, SchemaCursor.Create(JsonDocument.Parse(Schema).RootElement).Property(property)!.Types);

    [Fact]
    public void Types_MapScalarsAndSeveralCandidates()
    {
        SchemaCursor Of(string schema) => SchemaCursor.Create(JsonDocument.Parse(schema).RootElement);

        Assert.Equal(ExpressionTypes.Text, Of("""{"type":"string","format":"date-time"}""").Types);
        Assert.Equal(ExpressionTypes.Number, Of("""{"type":"integer"}""").Types);
        Assert.Equal(ExpressionTypes.Boolean, Of("""{"type":"boolean"}""").Types);
        Assert.Equal(ExpressionTypes.Number | ExpressionTypes.Text, Of("""{"anyOf":[{"type":"number"},{"type":"string"}]}""").Types);
        Assert.Equal(ExpressionTypes.Text | ExpressionTypes.Null, Of("""{"type":"string","nullable":true}""").Types);
        Assert.Equal(ExpressionTypes.Any, SchemaCursor.Unknown.Types);
    }

    [Fact]
    public void ToSchema_InlinesReferences_SoItCanBeEmbeddedElsewhere()
    {
        var items = SchemaCursor.Create(JsonDocument.Parse(Schema).RootElement).Property("items")!.Items()!;

        var inlined = items.ToSchema().ToJsonString();

        Assert.DoesNotContain("$ref", inlined, StringComparison.Ordinal);
        var rebuilt = ToolGraphShapes.ListOf(items.ToSchema());
        Assert.NotNull(rebuilt.Items()!.Property("id"));
        Assert.True(ToolGraphShapes.Same(items, rebuilt.Items()!));
    }

    [Fact]
    public void ToSchema_CutsARecursiveShapeToAnUnknownValue()
    {
        var tree = SchemaCursor.Create(JsonDocument.Parse(Schema).RootElement).Property("tree")!;

        var rebuilt = ToolGraphShapes.Of(tree.ToSchema());

        Assert.NotNull(rebuilt);
        Assert.DoesNotContain("$ref", tree.ToSchema().ToJsonString(), StringComparison.Ordinal);
    }
}
