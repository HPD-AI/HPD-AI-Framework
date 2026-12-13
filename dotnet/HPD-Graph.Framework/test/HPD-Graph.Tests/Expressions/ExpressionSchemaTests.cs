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
        var anyOf = definitions["expression"]!["anyOf"]!.AsArray().Select(item => item!["$ref"]?.GetValue<string>()).ToList();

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
        var arguments = equals["properties"]!["equals"]!;
        arguments["minItems"]!.GetValue<int>().Should().Be(2);
        arguments["maxItems"]!.GetValue<int>().Should().Be(3, "two operands and an options object");
        arguments["items"]!["properties"]!["ignoreCase"]!["type"]!.GetValue<string>().Should().Be("boolean");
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
        sort["prefixItems"]![1]!["x-hpd-field"]!.GetValue<bool>().Should().BeTrue();
        definitions["op.matches"]!["properties"]!["matches"]!["items"]!["properties"]!["options"]!["x-hpd-values"]!
            .AsArray().Should().HaveCount(5);
    }

    [Fact]
    public void RegisteredFunctionsAppearAutomatically()
    {
        var registry = ExpressionRegistry.Create([new RiskAbove()]);

        var definitions = Definitions(registry);

        definitions["op.riskAbove"]!["description"]!.GetValue<string>().Should().Be("Whether a risk score is above a threshold.");
        definitions["op.riskAbove"]!["x-hpd-category"]!.GetValue<string>().Should().Be("Function");
        definitions["expression"]!["anyOf"]!.AsArray().Should().Contain(item => item!["$ref"] != null && item["$ref"]!.GetValue<string>() == "#/$defs/op.riskAbove");
        Definitions().ContainsKey("op.riskAbove").Should().BeFalse();
    }

    [Fact]
    public void AFunctionMayNotTakeABuiltInName()
    {
        var clash = new RiskAboveNamed("gt");
        var act = () => ExpressionRegistry.Create([clash]);

        act.Should().Throw<ArgumentException>().WithMessage("*built-in*");
    }

    private sealed class RiskAboveNamed(string name) : IGraphFunction
    {
        public OperatorDescriptor Descriptor { get; } = new(
            name, OperatorCategory.Function, 0, 0, [], ExpressionTypes.Boolean, false, false, null, "", [], [], []);

        public JsonElement Invoke(GraphFunctionContext context) => JsonSerializer.SerializeToElement(true);
    }
}
