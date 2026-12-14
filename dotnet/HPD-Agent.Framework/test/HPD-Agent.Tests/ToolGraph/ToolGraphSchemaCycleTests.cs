using System.Text.Json;
using HPD.Agent.ToolGraph;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// Gemini rejects a schema with a <c>$ref</c> loop made only of required fields ("ref loops are only supported if they include
/// optional or nullable property values, or a potentially-zero-length array items"). The composed plan schema is recursive (an
/// expression holds expressions, a step holds steps), so every loop must pass through an optional property, a property that is
/// nullable in its own schema, or an <c>items</c> array that may be empty.
/// </summary>
public sealed class ToolGraphSchemaCycleTests
{
    private static JsonElement Full(bool descriptions, ToolGraphOperatorSet operators) =>
        ToolGraphSchema.Compose(ToolGraphPlan.AIContract.JsonSchema, null, descriptions, operators, ToolGraphSchemaMode.Full);

    [Fact]
    public void FullSchema_EveryRefLoopPassesThroughAnOptionalNullableOrEmptyableEdge()
    {
        foreach (var descriptions in new[] { false, true })
        {
            foreach (var operators in new[] { default, ToolGraphOperatorSet.WithMathExtras })
            {
                var schema = Full(descriptions, operators);
                Assert.Empty(RequiredOnlyLoops(schema));
                // The recursion this guards is really there: the loops exist, they are just not required-only.
                Assert.True(schema.GetProperty("$defs").TryGetProperty("expression", out _));
            }
        }
    }

    [Fact]
    public void MinimalSchema_HasNoRefLoop()
    {
        var schema = ToolGraphSchema.Compose(ToolGraphPlan.AIContract.JsonSchema, mode: ToolGraphSchemaMode.Minimal);

        Assert.Empty(RequiredOnlyLoops(schema));
        Assert.DoesNotContain("$ref", schema.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheWalker_FindsARequiredOnlyLoop_AndAcceptsOneThatIsBroken()
    {
        var required = """{"$ref":"#/$defs/a","$defs":{"a":{"type":"object","properties":{"x":{"type":"array","minItems":1,"items":{"$ref":"#/$defs/a"}}},"required":["x"]}}}""";
        var optional = """{"$ref":"#/$defs/a","$defs":{"a":{"type":"object","properties":{"x":{"type":"array","minItems":1,"items":{"$ref":"#/$defs/a"}}}}}}""";
        var emptyable = """{"$ref":"#/$defs/a","$defs":{"a":{"type":"object","properties":{"x":{"type":"array","items":{"$ref":"#/$defs/a"}}},"required":["x"]}}}""";
        var nullable = """{"$ref":"#/$defs/a","$defs":{"a":{"type":"object","properties":{"x":{"anyOf":[{"$ref":"#/$defs/a"},{"type":"null"}]}},"required":["x"]}}}""";
        var viaAnyOf = """{"$ref":"#/$defs/a","$defs":{"a":{"anyOf":[{"type":"string"},{"type":"object","properties":{"x":{"$ref":"#/$defs/a"}},"required":["x"]}]}}}""";

        Assert.NotEmpty(RequiredOnlyLoops(Parse(required)));
        Assert.NotEmpty(RequiredOnlyLoops(Parse(viaAnyOf)));
        Assert.Empty(RequiredOnlyLoops(Parse(optional)));
        Assert.Empty(RequiredOnlyLoops(Parse(emptyable)));
        Assert.Empty(RequiredOnlyLoops(Parse(nullable)));
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>
    /// The loops of the schema's <c>$ref</c> graph that have no safe edge: the graph of the edges that are NOT optional, nullable or
    /// emptyable, searched for a cycle. Returns the path of each loop found.
    /// </summary>
    private static List<string> RequiredOnlyLoops(JsonElement root)
    {
        var loops = new List<string>();
        var state = new Dictionary<string, bool>(StringComparer.Ordinal); // false: on the stack, true: done
        var stack = new List<string>();

        void Visit(string path, JsonElement node)
        {
            if (state.TryGetValue(path, out var done))
            {
                if (!done)
                    loops.Add(string.Join(" -> ", stack.SkipWhile(item => item != path).Append(path)));
                return;
            }
            state[path] = false;
            stack.Add(path);
            foreach (var (childPath, child) in Edges(root, path, node))
                Visit(childPath, child);
            stack.RemoveAt(stack.Count - 1);
            state[path] = true;
        }

        // Every definition is a start: a loop is searched in the edges that are not safe, which may not reach it from the root.
        Visit("#", root);
        if (root.TryGetProperty("$defs", out var definitions))
        {
            foreach (var definition in definitions.EnumerateObject())
                Visit("#/$defs/" + definition.Name, definition.Value);
        }
        return loops;
    }

    // The edges that make a loop a problem: a reference, a schema in an anyOf/oneOf/allOf, a required property that is not nullable, the items of an
    // array that cannot be empty. Optional properties, nullable properties and the items of an array without minItems are left out.
    private static IEnumerable<(string Path, JsonElement Node)> Edges(JsonElement root, string path, JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object)
            yield break;
        if (node.TryGetProperty("$ref", out var reference) && reference.GetString() is { } target && target.StartsWith("#/", StringComparison.Ordinal))
        {
            var resolved = root;
            foreach (var segment in target[2..].Split('/'))
                resolved = resolved.GetProperty(segment);
            yield return (target, resolved);
        }
        foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
        {
            if (!node.TryGetProperty(keyword, out var members) || members.ValueKind != JsonValueKind.Array)
                continue;
            var index = 0;
            foreach (var member in members.EnumerateArray())
                yield return ($"{path}/{keyword}/{index++}", member);
        }
        if (node.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
        {
            var required = node.TryGetProperty("required", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(static item => item.GetString()).ToHashSet() : [];
            foreach (var property in properties.EnumerateObject())
            {
                if (required.Contains(property.Name) && !IsNullable(property.Value))
                    yield return ($"{path}/properties/{property.Name}", property.Value);
            }
        }
        if (node.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object
            && node.TryGetProperty("minItems", out var min) && min.GetInt32() >= 1)
            yield return ($"{path}/items", items);
        if (node.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object)
            yield return ($"{path}/additionalProperties", additional);
    }

    // Nullable in the property's own schema (not through a reference): a type list with null, or an inline anyOf/oneOf member of type null.
    private static bool IsNullable(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return false;
        if (schema.TryGetProperty("type", out var type))
        {
            if (type.ValueKind == JsonValueKind.String && type.GetString() == "null") return true;
            if (type.ValueKind == JsonValueKind.Array && type.EnumerateArray().Any(static item => item.GetString() == "null")) return true;
        }
        foreach (var keyword in new[] { "anyOf", "oneOf" })
        {
            if (schema.TryGetProperty(keyword, out var members) && members.ValueKind == JsonValueKind.Array
                && members.EnumerateArray().Any(IsNullable))
                return true;
        }
        return false;
    }
}
