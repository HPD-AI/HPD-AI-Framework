using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;

namespace HPD.Graph.Tests.Expressions;

public class ExpressionSchemaTests
{
    private sealed class RiskAbove : IGraphFunction
    {
        public OperatorDescriptor Descriptor { get; } = new(
            "riskAbove", OperatorCategory.Function, 2, 2, [ExpressionTypes.Number], ExpressionTypes.Boolean,
            Approximate: false, AcceptsMissing: false, Symbol: null, "Whether a risk score is above a threshold.", [], [], []);

        public JsonElement Invoke(GraphFunctionContext context) =>
            JsonSerializer.SerializeToElement(context.Arguments[0].GetDecimal() > context.Arguments[1].GetDecimal());
    }

    private static JsonObject Definitions(ExpressionRegistry? registry = null) =>
        ExpressionSchema.Generate(registry ?? ExpressionRegistry.BuiltIn)["$defs"]!.AsObject();

    [Fact]
    public void EveryOperatorHasADefinition_AndTheExpressionListsThemAll()
    {
        var definitions = Definitions();
        var anyOf = definitions["single"]!["anyOf"]!.AsArray().Select(item => item!["$ref"]?.GetValue<string>()).ToList();

        foreach (var descriptor in ExpressionOperators.Descriptors)
        {
            definitions.ContainsKey("op." + descriptor.Name).Should().BeTrue(descriptor.Name);
            anyOf.Should().Contain("#/$defs/op." + descriptor.Name);
            definitions["op." + descriptor.Name]!["description"]!.GetValue<string>().Should().Be(descriptor.Description);
        }
    }

    [Fact]
    public void ADefinitionStatesArityTypesOptionsAndExactness()
    {
        var definitions = Definitions();

        var equals = definitions["op.equals"]!;
        var shapes = equals["properties"]!["equals"]!["anyOf"]!.AsArray();
        shapes.Select(shape => (shape!["minItems"]!.GetValue<int>(), shape["maxItems"]!.GetValue<int>()))
            .Should().Equal((2, 2), (3, 3));
        shapes[1]!["prefixItems"]![2]!["properties"]!["ignoreCase"]!["type"]!.GetValue<string>().Should().Be("boolean");
        equals["x-hpd-result"]!.AsArray().Select(item => item!.GetValue<string>()).Should().Equal("boolean");
        equals["additionalProperties"]!.GetValue<bool>().Should().BeFalse();

        definitions["op.sqrt"]!["x-hpd-approximate"]!.GetValue<bool>().Should().BeTrue();
        definitions["op.add"]!["x-hpd-approximate"]!.GetValue<bool>().Should().BeFalse();

        // A single argument may be written without the list.
        definitions["op.not"]!["properties"]!["not"]!["anyOf"].Should().NotBeNull();
        definitions["op.now"]!["properties"]!["now"]!["maxItems"]!.GetValue<int>().Should().Be(0);

        var filter = definitions["op.filter"]!["properties"]!["filter"]!["anyOf"]?[0] ?? definitions["op.filter"]!["properties"]!["filter"]!;
        filter["prefixItems"]![1]!["x-hpd-per-item"]!.GetValue<bool>().Should().BeTrue();
        var sort = definitions["op.sort"]!["properties"]!["sort"]!;
        (sort["anyOf"]?[0] ?? sort)["prefixItems"]![1]!["x-hpd-field"]!.GetValue<bool>().Should().BeTrue();
        definitions["op.matches"]!["properties"]!["matches"]!["anyOf"]![1]!["prefixItems"]![2]!["properties"]!["options"]!["x-hpd-values"]!
            .AsArray().Should().HaveCount(5);
    }

    [Fact]
    public void RegisteredFunctionsAppearAutomatically()
    {
        var registry = ExpressionRegistry.Create([new RiskAbove()]);

        var definitions = Definitions(registry);

        definitions["op.riskAbove"]!["description"]!.GetValue<string>().Should().Be("Whether a risk score is above a threshold.");
        definitions["op.riskAbove"]!["x-hpd-category"]!.GetValue<string>().Should().Be("Function");
        definitions["single"]!["anyOf"]!.AsArray().Should().Contain(item => item!["$ref"] != null && item["$ref"]!.GetValue<string>() == "#/$defs/op.riskAbove");
        Definitions().ContainsKey("op.riskAbove").Should().BeFalse();
    }

    [Fact]
    public void AFunctionMayNotTakeABuiltInName()
    {
        var clash = new RiskAboveNamed("gt");
        var act = () => ExpressionRegistry.Create([clash]);

        act.Should().Throw<ArgumentException>().WithMessage("*built-in*");
    }

    [Theory]
    [InlineData("""{"equals": ["${a}", "x"]}""")]
    [InlineData("""{"equals": ["${a}", "x", {"ignoreCase": true}]}""")]
    [InlineData("""{"equals": ["${a}", {"literal": {"ignoreCase": true}}]}""")]
    [InlineData("""{"in": ["${x}", ["a", "b"]]}""")]
    [InlineData("""{"in": ["${x}", ["a", "b"], {"ignoreCase": true}]}""")]
    [InlineData("""["${a}", 1, {"add": [1, 2]}]""")]
    [InlineData("""{"length": [[1, 2, 3]]}""")]
    [InlineData("""{"length": "${items}"}""")]
    [InlineData("""{"not": true}""")]
    [InlineData("""{"concat": ["a", "b", "c"]}""")]
    [InlineData("""{"matches": ["${a}", "^x", {"options": "ignoreCase"}]}""")]
    [InlineData("""{"round": ["${a}", 2]}""")]
    [InlineData("""{"literal": [1, 2]}""")]
    public void TheSchemaAcceptsWhatTheReaderReads(string json)
    {
        var read = () => ExpressionJson.Parse(json);
        read.Should().NotThrow();
        ExpressionRegistry.BuiltIn.Check(ExpressionJson.Parse(json)).Should().BeEmpty();
        Valid(json).Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"length": [1, 2, 3]}""")] // the value array is the argument list: three arguments
    [InlineData("""{"equals": ["${a}", "x", {"ignoreCase": true}, {"ignoreCase": true}]}""")]
    [InlineData("""{"equals": ["${a}", "x", {"unknown": true}]}""")]
    [InlineData("""{"equals": ["${a}", {"ignoreCase": true}, "x"]}""")]
    [InlineData("""{"add": [1, 2, {"ignoreCase": true}]}""")]
    [InlineData("""{"not": [true, false]}""")]
    public void TheSchemaRejectsWhatTheReaderOrTheLoadCheckRejects(string json)
    {
        Valid(json).Should().BeFalse();
        bool Rejected()
        {
            try
            {
                return ExpressionRegistry.BuiltIn.Check(ExpressionJson.Parse(json)).Count > 0;
            }
            catch (JsonException)
            {
                return true;
            }
        }
        Rejected().Should().BeTrue();
    }

    private static readonly JsonObject Schema = ExpressionSchema.Generate(ExpressionRegistry.BuiltIn);

    private static bool Valid(string json) => SchemaCheck.Valid(Schema, Schema, JsonNode.Parse(json));

    /// <summary>The subset of JSON Schema 2020-12 the expression schema uses.</summary>
    private static class SchemaCheck
    {
        public static bool Valid(JsonObject root, JsonNode? schema, JsonNode? value)
        {
            if (schema is JsonValue flag)
                return flag.GetValue<bool>();
            var rules = schema!.AsObject();
            if (rules["$ref"] is { } reference)
            {
                var name = reference.GetValue<string>()["#/$defs/".Length..];
                if (!Valid(root, root["$defs"]![name], value))
                    return false;
            }
            if (rules["anyOf"] is JsonArray anyOf && !anyOf.Any(option => Valid(root, option, value)))
                return false;
            if (rules["type"] is { } type)
            {
                var types = type is JsonArray list ? list.Select(item => item!.GetValue<string>()).ToList() : [type.GetValue<string>()];
                if (!types.Contains(TypeOf(value)) && !(types.Contains("number") && TypeOf(value) == "integer"))
                    return false;
            }
            if (value is JsonArray array)
            {
                if (rules["minItems"] is { } min && array.Count < min.GetValue<int>())
                    return false;
                if (rules["maxItems"] is { } max && array.Count > max.GetValue<int>())
                    return false;
                var prefix = rules["prefixItems"] as JsonArray ?? [];
                for (var index = 0; index < array.Count; index++)
                {
                    var itemSchema = index < prefix.Count ? prefix[index] : rules["items"];
                    if (itemSchema is not null && !Valid(root, itemSchema, array[index]))
                        return false;
                }
            }
            if (value is JsonObject obj)
            {
                var properties = rules["properties"] as JsonObject;
                if (rules["required"] is JsonArray required && required.Any(name => !obj.ContainsKey(name!.GetValue<string>())))
                    return false;
                foreach (var (name, member) in obj)
                {
                    if (properties?[name] is { } propertySchema)
                    {
                        if (!Valid(root, propertySchema, member))
                            return false;
                    }
                    else if (rules["additionalProperties"] is JsonValue additional && !additional.GetValue<bool>())
                        return false;
                }
            }
            return true;
        }

        private static string TypeOf(JsonNode? value) => value switch
        {
            null => "null",
            JsonArray => "array",
            JsonObject => "object",
            _ => value.GetValueKind() switch
            {
                JsonValueKind.String => "string",
                JsonValueKind.True or JsonValueKind.False => "boolean",
                JsonValueKind.Number => value.ToJsonString().Contains('.') ? "number" : "integer",
                _ => "null"
            }
        };
    }

    private sealed class RiskAboveNamed(string name) : IGraphFunction
    {
        public OperatorDescriptor Descriptor { get; } = new(
            name, OperatorCategory.Function, 0, 0, [], ExpressionTypes.Boolean, false, false, null, "", [], [], []);

        public JsonElement Invoke(GraphFunctionContext context) => JsonSerializer.SerializeToElement(true);
    }
}
