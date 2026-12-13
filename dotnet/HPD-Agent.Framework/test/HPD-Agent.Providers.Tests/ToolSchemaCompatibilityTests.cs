using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Providers;
using HPD.Agent.ToolGraph;

namespace HPD.Agent.Providers.Tests;

/// <summary>Where <see cref="ToolSchemaCompatibility"/> hosts relocated definitions, and that every reference follows.</summary>
public sealed class ToolSchemaCompatibilityTests
{
    private static readonly ToolSchemaCompatibility Relocating = new("Test") { RelocateDefinitions = true };

    private static JsonNode Adapt(string schema) =>
        JsonNode.Parse(Relocating.Adapt("probe", JsonDocument.Parse(schema).RootElement).GetRawText())!;

    private static IEnumerable<string> References(JsonNode? node) => node switch
    {
        JsonObject obj => obj.SelectMany(pair => pair.Key == "$ref" && pair.Value is JsonValue value ? [value.GetValue<string>()] : References(pair.Value)),
        JsonArray array => array.SelectMany(References),
        _ => []
    };

    private static JsonNode? Resolve(JsonNode root, string reference)
    {
        var node = root;
        foreach (var segment in reference.TrimStart('#').Split('/', StringSplitOptions.RemoveEmptyEntries))
            node = node?[segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)];
        return node;
    }

    [Fact]
    public void TheComposedToolGraphPlan_IsHostedUnderStepsNotTheIntegerProperty_AndEveryReferenceResolves()
    {
        var original = ToolGraphPlan.AIContract.JsonSchema;
        var composed = ToolGraphSchema.Compose(original, mode: ToolGraphSchemaMode.Full);
        var sent = JsonNode.Parse(Relocating.Adapt("execute_tool_graph", composed).GetRawText())!;

        var properties = sent["properties"]!.AsObject();
        Assert.Equal(JsonNode.Parse(composed.GetRawText())!["properties"]!.AsObject().Select(static p => p.Key), properties.Select(static p => p.Key));
        Assert.Null(sent["$defs"]);
        var hosts = properties.Where(static p => p.Value!["$defs"] is not null).ToArray();
        var host = Assert.Single(hosts);
        Assert.Equal("steps", host.Key);
        Assert.Contains(host.Value!["type"]!.GetValue<string>(), new[] { "array", "object" });
        var references = References(sent).Distinct().ToArray();
        Assert.NotEmpty(references);
        Assert.All(references, reference => Assert.NotNull(Resolve(sent, reference)));
        Assert.All(references, static reference => Assert.StartsWith("#/properties/steps/$defs/", reference, StringComparison.Ordinal));
        Assert.Equal(JsonNode.Parse(composed.GetRawText())!["$defs"]!.AsObject().Count, host.Value!["$defs"]!.AsObject().Count);
    }

    [Fact]
    public void ScalarRootProperties_AreSkippedAsHosts()
    {
        var sent = Adapt("""
            {"type":"object","properties":{"n":{"type":"integer"},"s":{"type":"string"},"items":{"type":"array","items":{"$ref":"#/$defs/A"}}},"$defs":{"A":{"type":"string"}}}
            """);

        Assert.Null(sent["properties"]!["n"]!["$defs"]);
        Assert.Null(sent["properties"]!["s"]!["$defs"]);
        Assert.NotNull(sent["properties"]!["items"]!["$defs"]!["A"]);
        Assert.Equal("#/properties/items/$defs/A", sent["properties"]!["items"]!["items"]!["$ref"]!.GetValue<string>());
        Assert.Equal(["n", "s", "items"], sent["properties"]!.AsObject().Select(static p => p.Key));
    }

    [Fact]
    public void WithOnlyScalarProperties_TheFirstPropertyHostsThem()
    {
        var sent = Adapt("""{"type":"object","properties":{"n":{"type":"integer"},"m":{"$ref":"#/$defs/A"}},"$defs":{"A":{"type":"string"}}}""");

        Assert.NotNull(sent["properties"]!["n"]!["$defs"]!["A"]);
        Assert.Equal("#/properties/n/$defs/A", sent["properties"]!["m"]!["$ref"]!.GetValue<string>());
    }

    [Fact]
    public void ASchemaWithoutDefinitions_IsReturnedAsItIs()
    {
        var schema = JsonDocument.Parse("""{"type":"object","properties":{"a":{"type":"integer"},"b":{"type":"array","items":{"type":"string"}}}}""").RootElement;

        Assert.Equal(schema.GetRawText(), Relocating.Adapt("probe", schema).GetRawText());
    }

    [Fact]
    public void ReferencesInsideAnyOfOneOfItemsAndAdditionalProperties_AreRewritten()
    {
        var sent = Adapt("""
            {"type":"object",
             "properties":{
               "list":{"type":"array","items":{"anyOf":[{"$ref":"#/$defs/A"},{"type":"null"}]}},
               "map":{"type":"object","additionalProperties":{"$ref":"#/$defs/B"}},
               "pick":{"oneOf":[{"$ref":"#/$defs/A"},{"$ref":"#/$defs/B"}]}},
             "$defs":{
               "A":{"type":"object","properties":{"next":{"anyOf":[{"$ref":"#/$defs/B"}]}}},
               "B":{"type":"array","items":{"oneOf":[{"$ref":"#/$defs/A"}]},"additionalProperties":{"$ref":"#/$defs/A"}}}}
            """);

        var references = References(sent).ToArray();
        Assert.Equal(7, references.Length);
        Assert.All(references, static reference => Assert.StartsWith("#/properties/list/$defs/", reference, StringComparison.Ordinal));
        Assert.All(references, reference => Assert.NotNull(Resolve(sent, reference)));
        Assert.Null(sent["$defs"]);
    }

    [Fact]
    public void ARootUnion_IsStillRefused()
    {
        Assert.Throws<NotSupportedException>(() => Adapt("""{"anyOf":[{"type":"object"}],"$defs":{"A":{}}}"""));
    }
}
