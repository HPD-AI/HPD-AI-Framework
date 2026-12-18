using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolGraph;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>The operator subset (048 6.4b follow-up): the set itself, the schema, the checker and the repair.</summary>
public sealed class ToolGraphOperatorSetTests
{
    private static JsonElement Base => ToolGraphPlan.AIContract.JsonSchema;

    private static IReadOnlyList<string> Operators(JsonElement schema) =>
        [.. schema.GetProperty("$defs").EnumerateObject().Where(static d => d.Name.StartsWith("op.", StringComparison.Ordinal)).Select(static d => d.Name[3..])];

    [Fact]
    public void TheMathExtras_AreThirtyTwoBuiltInOperators()
    {
        Assert.Equal(32, ToolGraphOperatorSet.MathExtras.Count);
        Assert.Equal(32, ToolGraphOperatorSet.MathExtras.Distinct().Count());
        Assert.All(ToolGraphOperatorSet.MathExtras, static name => Assert.NotNull(ExpressionOperators.Descriptor(name)));
        Assert.Equal(ToolGraphOperatorSet.MathExtras.Order(StringComparer.Ordinal),
            ExpressionOperators.Descriptors
                .Where(static d => d.Category is OperatorCategory.Power or OperatorCategory.Trigonometry or OperatorCategory.Bit or OperatorCategory.Integer)
                .Select(static d => d.Name).Where(static name => name is not ("isEven" or "isOdd")).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheDefault_LeavesOutTheMathExtrasOnly()
    {
        Assert.Equal(146, ExpressionOperators.Descriptors.Count);
        Assert.Equal(114, ToolGraphOperatorSet.Default.Descriptors().Count());
        Assert.Equal(146, ToolGraphOperatorSet.WithMathExtras.Descriptors().Count());
        Assert.Equal(ToolGraphOperatorSet.Default, default);
        Assert.True(ToolGraphOperatorSet.Default.Contains("isEven"));
        Assert.True(ToolGraphOperatorSet.Default.Contains("isOdd"));
        Assert.True(ToolGraphOperatorSet.Default.Contains("add"));
        Assert.False(ToolGraphOperatorSet.Default.Contains("sin"));
        Assert.True(ToolGraphOperatorSet.Default.IsDisabled("sin"));
        Assert.True(ToolGraphOperatorSet.WithMathExtras.Contains("sin"));
        Assert.False(ToolGraphOperatorSet.Default.Contains("riskAbove"));
        Assert.False(ToolGraphOperatorSet.Default.IsDisabled("riskAbove"));
    }

    // ---- schema ----

    [Fact]
    public void TheDefaultSchema_HasNoMathExtras_AndHostFunctionsStay()
    {
        var registry = ExpressionRegistry.Create([new ToolGraphSchemaTests.RiskAbove()]);
        var names = Operators(ToolGraphSchema.Compose(Base, registry.Functions, mode: ToolGraphSchemaMode.Full));

        Assert.Equal(115, names.Count);
        Assert.Contains("riskAbove", names);
        Assert.Contains("isEven", names);
        Assert.Contains("add", names);
        Assert.Empty(names.Intersect(ToolGraphOperatorSet.MathExtras));
        Assert.Equal(114, Operators(ToolGraphSchema.Compose(Base, mode: ToolGraphSchemaMode.Full)).Count);
    }

    [Fact]
    public void WithMathExtras_TheSchemaHasEveryBuiltIn_AndHostFunctionsStay()
    {
        var registry = ExpressionRegistry.Create([new ToolGraphSchemaTests.RiskAbove()]);
        var composed = ToolGraphSchema.Compose(Base, registry.Functions, operators: ToolGraphOperatorSet.WithMathExtras, mode: ToolGraphSchemaMode.Full);
        var names = Operators(composed);

        Assert.Equal(147, names.Count);
        Assert.Contains("riskAbove", names);
        Assert.Equal(146, Operators(ToolGraphSchema.Compose(Base, null, operators: ToolGraphOperatorSet.WithMathExtras, mode: ToolGraphSchemaMode.Full)).Count);
        Assert.All(ToolGraphOperatorSet.MathExtras, name => Assert.Contains(name, names));
    }

    [Fact]
    public void TheDefaultSchema_EveryReferenceResolves()
    {
        var composed = ToolGraphSchema.Compose(Base, mode: ToolGraphSchemaMode.Full);
        var definitions = composed.GetProperty("$defs");
        var text = composed.GetRawText();
        for (var at = text.IndexOf("#/$defs/", StringComparison.Ordinal); at >= 0; at = text.IndexOf("#/$defs/", at + 1, StringComparison.Ordinal))
        {
            var name = text[(at + "#/$defs/".Length)..text.IndexOf('"', at)];
            Assert.True(definitions.TryGetProperty(name, out _), name);
        }
        Assert.False(text.Contains("#/$defs/op.sin\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Descriptions_AreOffByDefault_AndOnWithTheSwitch()
    {
        var off = ToolGraphSchema.Compose(Base, mode: ToolGraphSchemaMode.Full).GetProperty("$defs");
        var on = ToolGraphSchema.Compose(Base, includeDescriptions: true, mode: ToolGraphSchemaMode.Full).GetProperty("$defs");

        foreach (var definition in off.EnumerateObject().Where(static d => d.Name.StartsWith("op.", StringComparison.Ordinal)))
            Assert.False(definition.Value.TryGetProperty("description", out _), definition.Name);
        Assert.False(off.GetProperty("options.ignoreCase").GetProperty("properties").GetProperty("ignoreCase").TryGetProperty("description", out _));
        Assert.Equal(ExpressionOperators.Descriptor("add")!.Description, on.GetProperty("op.add").GetProperty("description").GetString());
        Assert.True(on.GetProperty("options.ignoreCase").GetProperty("properties").GetProperty("ignoreCase").TryGetProperty("description", out _));
    }

    // ---- checker ----

    private static IReadOnlyList<ToolGraphPlanError> Check(string when, ToolGraphOperatorSet operators = default)
    {
        using var document = JsonDocument.Parse("{\"steps\":[{\"id\":\"a\",\"call\":\"SearchIssues\",\"args\":{\"query\":\"x\"}},{\"call\":\"Raw\",\"when\":" + when + "}]}");
        return ToolGraphPlanChecker.Check(document.RootElement.Clone(), ToolGraphTestCatalog.Instance, new ToolGraphSettings(),
            ToolGraphPlanChecker.DefaultExcluded, null, operators);
    }

    [Fact]
    public void ADisabledOperator_IsUnknown_AtItsPath_WithoutCloseDisabledNames()
    {
        var error = Assert.Single(Check("""{"gt":[{"sqrt":["${a.total}"]},2]}"""));

        Assert.Equal(("unknown_operator", "steps[1].when.gt[0].sqrt"), (error.Code, error.Path));
        Assert.Contains("'sqrt'", error.Message, StringComparison.Ordinal);
        Assert.Contains("not enabled for this agent", error.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("Did you mean", error.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void ANameCloseToADisabledOperator_IsNotSuggestedTheDisabledOne()
    {
        var error = Assert.Single(Check("""{"sinn":["${a.total}"]}"""));

        Assert.Equal("unknown_operator", error.Code);
        Assert.DoesNotContain("'sin'", error.Hint ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("'sinh'", error.Hint ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void ADisabledOperator_IsOkWhenTheSetEnablesIt()
    {
        const string when = """{"gt":[{"sqrt":["${a.total}"]},2]}""";

        Assert.Empty(Check(when, ToolGraphOperatorSet.WithMathExtras));
        Assert.Single(Check(when));
        Assert.Empty(Check("""{"isEven":["${a.total}"]}"""));
    }

    // ---- repair ----

    private static ToolGraphRepairResult Repair(string when, ToolGraphOperatorSet operators = default)
    {
        using var document = JsonDocument.Parse("{\"steps\":[{\"id\":\"a\",\"call\":\"Raw\"},{\"call\":\"Raw\",\"when\":" + when + "}]}");
        return ToolGraphPlanRepair.Repair(document.RootElement.Clone(), null, operators);
    }

    [Fact]
    public void Repair_DoesNotRewriteASpellingIntoADisabledOperator()
    {
        const string when = """{"ISEVEN":["${a.total}"]}""";
        const string disabled = """{"BITAND":["${a.total}",1]}""";

        Assert.NotEmpty(Repair(when).Applied);
        Assert.Empty(Repair(disabled).Applied);
        var enabled = Repair(disabled, ToolGraphOperatorSet.WithMathExtras);
        Assert.NotEmpty(enabled.Applied);
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""{"bitAnd":["${a.total}",1]}"""), JsonNode.Parse(enabled.Plan.GetProperty("steps")[1].GetProperty("when").GetRawText())));
    }

    [Fact]
    public async Task TheValidator_TakesTheSameSet()
    {
        using var document = JsonDocument.Parse("""{"steps":[{"id":"a","call":"SearchIssues","args":{"query":"x"}},{"call":"Raw","when":{"gt":[{"sqrt":["${a.total}"]},2]}}]}""");
        var plan = document.RootElement.Clone();
        var activation = new NoActivation();

        var off = await ToolGraphPlanValidator.ValidateAsync(plan, ToolGraphTestCatalog.Instance, activation, new ToolGraphSettings(), ToolGraphPlanChecker.DefaultExcluded, default);
        var on = await ToolGraphPlanValidator.ValidateAsync(plan, ToolGraphTestCatalog.Instance, activation, new ToolGraphSettings(), ToolGraphPlanChecker.DefaultExcluded, default,
            operators: ToolGraphOperatorSet.WithMathExtras);

        Assert.Equal("unknown_operator", Assert.Single(off.Errors).Code);
        Assert.Empty(on.Errors);
    }

    private sealed class NoActivation : IToolGraphActivation
    {
        public Task<IReadOnlyList<ActivationOutcome>> ActivateAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ActivationOutcome>>([]);
    }
}
