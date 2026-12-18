using System.Text.Json;
using HPD.Agent.ToolGraph;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>The composed plan schema: placeholders replaced by the operator vocabulary of HPD Graph and host functions.</summary>
public sealed class ToolGraphSchemaTests
{
    private static JsonElement Base => ToolGraphPlan.AIContract.JsonSchema;

    // The tests of this class read the full vocabulary with its descriptions; the defaults of the composer (the default operator
    // set, no descriptions) are covered by ToolGraphOperatorSetTests.
    private static JsonElement Compose(IReadOnlyCollection<IGraphFunction>? functions = null, bool descriptions = true) =>
        ToolGraphSchema.Compose(Base, functions, descriptions, ToolGraphOperatorSet.WithMathExtras, mode: ToolGraphSchemaMode.Full);

    internal sealed class RiskAbove : IGraphFunction
    {
        public OperatorDescriptor Descriptor { get; } = new(
            "riskAbove", OperatorCategory.Function, 2, 2, [ExpressionTypes.Number], ExpressionTypes.Boolean, false, false, null,
            "Whether the risk of a ticket is above a level.", [], [], []);

        public JsonElement Invoke(GraphFunctionContext context) => JsonDocument.Parse("true").RootElement.Clone();
    }

    private sealed class Variadic : IGraphFunction
    {
        public OperatorDescriptor Descriptor { get; } = new(
            "scoreOf", OperatorCategory.Function, 0, null, [ExpressionTypes.Any], ExpressionTypes.Number, false, false, null, "A score.", [], [], []);

        public JsonElement Invoke(GraphFunctionContext context) => JsonDocument.Parse("1").RootElement.Clone();
    }

    [Fact]
    public void Compose_ReplacesEveryPlaceholder_AndEveryReferenceResolves()
    {
        var composed = Compose();
        var text = composed.GetRawText();

        Assert.DoesNotContain("x-hpd-schema", text, StringComparison.Ordinal);
        var references = new List<string>();
        References(composed, references);
        Assert.NotEmpty(references);
        var definitions = composed.GetProperty("$defs");
        Assert.All(references, reference => Assert.True(definitions.TryGetProperty(reference["#/$defs/".Length..], out _), reference));
        // Step and the plan's other generated definitions are kept.
        Assert.True(definitions.TryGetProperty("Step", out _));
        Assert.Equal(ExpressionOperators.Descriptors.Count, definitions.EnumerateObject().Count(static d => d.Name.StartsWith("op.", StringComparison.Ordinal)));
    }

    [Fact]
    public void Compose_PointsStepWhenAtTheWhenDefinition_AndConditionsAtExpression()
    {
        var steps = Compose().GetProperty("$defs").GetProperty("Step").GetProperty("oneOf");

        var call = steps[0].GetProperty("properties");
        Assert.Equal("#/$defs/when", call.GetProperty("when").GetProperty("anyOf")[0].GetProperty("$ref").GetString());
        Assert.Equal("Condition; the step is skipped unless true.", call.GetProperty("when").GetProperty("description").GetString());
        Assert.Equal("#/$defs/expression", call.GetProperty("repeat").GetProperty("properties").GetProperty("until").GetProperty("anyOf")[0].GetProperty("$ref").GetString());
    }

    [Fact]
    public void Compose_CopiesTheBaseSchemaOnlyWhenItHasPlaceholders()
    {
        var plain = JsonDocument.Parse("""{"type":"object","properties":{"a":{"type":"string"}}}""").RootElement;

        Assert.Equal(plain.GetRawText(), ToolGraphSchema.Compose(plain, mode: ToolGraphSchemaMode.Full).GetRawText());
        Assert.Throws<InvalidOperationException>(() => ToolGraphSchema.Compose(JsonDocument.Parse("""{"properties":{"a":{"x-hpd-schema":"nope"}}}""").RootElement, mode: ToolGraphSchemaMode.Full));
    }

    [Fact]
    public void Compose_IsDeterministic()
    {
        Assert.Equal(Compose().GetRawText(), Compose().GetRawText());
        Assert.Equal(Compose([new RiskAbove()]).GetRawText(), Compose([new RiskAbove()]).GetRawText());
    }

    [Theory]
    // literals, references and text
    [InlineData("1")]
    [InlineData("\"text\"")]
    [InlineData("\"${a.b}\"")]
    [InlineData("true")]
    [InlineData("null")]
    // operators, nested, variadic, no operands
    [InlineData("""{"equals":["${a.x}",1]}""")]
    [InlineData("""{"gt":[{"add":["${a}","${b}"]},10]}""")]
    [InlineData("""{"add":[1,2,3,4,5]}""")]
    [InlineData("""{"now":[]}""")]
    [InlineData("""{"all":[{"exists":["${a}"]},{"not":[{"isNull":["${b}"]}]}]}""")]
    // a bare array is a list of operands: nested, with references and expressions, and as the one argument [[...]]
    [InlineData("""{"in":["${x}",["a","b"]]}""")]
    [InlineData("""{"in":["${x}",["${a.id}",{"upper":["b"]},[1,[2,3]]]]}""")]
    [InlineData("""{"sum":[[1,2,3]]}""")]
    [InlineData("""{"count":[[1,[2],{"add":[1,2]}]]}""")]
    [InlineData("""[1,"${a}",{"add":[1,2]},[[]]]""")]
    [InlineData("""{"list":[1,2]}""")]
    // literal objects
    [InlineData("""{"literal":{"a":[1,2]}}""")]
    [InlineData("""{"equals":["${a.meta}",{"literal":{"k":"v"}}]}""")]
    // options last
    [InlineData("""{"equals":["${a}","B",{"ignoreCase":true}]}""")]
    [InlineData("""{"matches":["${t}","^fix",{"options":["ignoreCase","multiline"]}]}""")]
    [InlineData("""{"stddev":["${xs}",{"sample":true}]}""")]
    public void TheExpressionDefinition_AcceptsWhatTheReaderReads(string expression)
    {
        var composed = Compose();

        Assert.True(MiniJsonSchema.IsValid(composed, "expression", expression), expression);
        using var document = JsonDocument.Parse(expression);
        ExpressionJson.Read(document.RootElement);
    }

    [Theory]
    [InlineData("""{"build.status":"x"}""")]
    [InlineData("""{"Equals":["${a}",1]}""")]
    [InlineData("""{"a":1,"b":2}""")]
    [InlineData("""{}""")]
    [InlineData("""{"equals":["${a}",1,2,3]}""")]
    [InlineData("""{"now":[1]}""")]
    [InlineData("""{"equals":["${a}",1],"gt":["${b}",1]}""")]
    [InlineData("""{"equals":["${a}","B",{"ignoreCase":"yes"}]}""")]
    [InlineData("""{"equals":["${a}","B",{"bogus":true}]}""")]
    [InlineData("""{"upstream":"oneSuccess"}""")]
    [InlineData("""{"literal":1,"x":2}""")]
    public void TheExpressionDefinition_RejectsWhatIsNotAnExpression(string expression) =>
        Assert.False(MiniJsonSchema.IsValid(Compose(), "expression", expression), expression);

    [Theory]
    // The schema documents the list form; the reader also accepts one argument without the list.
    [InlineData("""{"not":{"isNull":["${a}"]}}""")]
    [InlineData("""{"exists":"${a}"}""")]
    public void TheSingleArgumentForm_IsReadByGraphButNotInTheSchema(string expression)
    {
        Assert.False(MiniJsonSchema.IsValid(Compose(), "expression", expression));
        using var document = JsonDocument.Parse(expression);
        ExpressionJson.Read(document.RootElement);
    }

    [Fact]
    public void TheOptionsPosition_IsLeftToTheReader()
    {
        var composed = Compose();
        // The schema cannot say "last only" without prefixItems: it accepts the object first and one operand too many;
        // the reader reads it as an operator, so the checker reports unknown_operator.
        const string misplaced = """{"equals":[{"ignoreCase":true},"a"]}""";

        Assert.True(MiniJsonSchema.IsValid(composed, "expression", misplaced));
        using var document = JsonDocument.Parse(misplaced);
        var expression = Assert.IsType<OperatorExpression>(ExpressionJson.Read(document.RootElement));
        Assert.Equal("ignoreCase", Assert.IsType<OperatorExpression>(expression.Arguments[0]).Operator);
        Assert.Equal(ExpressionErrors.UnknownOperator, Assert.Single(ExpressionRegistry.BuiltIn.Check(expression)).CodeName);
    }

    [Theory]
    [InlineData("""{"upstream":"oneSuccess"}""", true)]
    [InlineData("""{"upstream":"allDoneOneSuccess"}""", true)]
    [InlineData("""{"upstream":"sometimes"}""", false)]
    [InlineData("""{"all":[{"upstream":"allDone"},{"exists":["${a}"]}]}""", true)]
    [InlineData("""{"all":[{"upstream":"allDone"}]}""", true)]
    [InlineData("""{"any":[{"upstream":"allDone"}]}""", false)]
    [InlineData("""{"not":[{"upstream":"allDone"}]}""", false)]
    [InlineData("""{"equals":["${a}",1]}""", true)]
    public void TheWhenDefinition_TakesUpstreamAloneOrInAnAll(string when, bool accepted)
    {
        var composed = Compose();

        Assert.Equal(accepted, MiniJsonSchema.IsValid(composed, "when", when));
        // upstream is never an expression
        Assert.Equal(!when.Contains("upstream", StringComparison.Ordinal) && accepted, MiniJsonSchema.IsValid(composed, "expression", when));
    }

    [Fact]
    public void ThePlanSchema_AcceptsTheExamplePlan_AndRejectsAFreeKeyCondition()
    {
        var composed = Compose();

        Assert.True(MiniJsonSchema.IsValid(composed, composed, ToolGraphPlanSchemaTests.Example));
        Assert.False(MiniJsonSchema.IsValid(composed, composed, """{"steps":[{"call":"A","when":{"build.status":"x"}}]}"""));
        Assert.False(MiniJsonSchema.IsValid(composed, composed, """{"steps":[{"call":"A","repeat":{"until":{"upstream":"allDone"},"max":2}}]}"""));
        Assert.True(MiniJsonSchema.IsValid(composed, composed, """{"steps":[{"call":"A","when":{"all":[{"upstream":"oneSuccess"},{"gt":["${a.n}",1]}]}}]}"""));
    }

    // The schema leaves the minimum operand count to the checker (a Gemini-safe ref loop needs an array that may be empty).
    [Theory]
    [InlineData("""{"equals":["${a}"]}""")]
    [InlineData("""{"add":[]}""")]
    [InlineData("""{"all":[]}""")]
    public void TheExpressionDefinition_LeavesTheMinimumCountToTheChecker(string expression)
    {
        Assert.True(MiniJsonSchema.IsValid(Compose(), "expression", expression), expression);
        using var document = JsonDocument.Parse("{\"steps\":[{\"id\":\"a\",\"value\":1},{\"call\":\"Raw\",\"when\":" + expression + "}]}");
        var errors = ToolGraphPlanChecker.Check(document.RootElement.Clone(), ToolGraphTestCatalog.Instance, new ToolGraphSettings(), ToolGraphPlanChecker.DefaultExcluded, null);
        Assert.Contains(errors, error => error.Code == "arity");
    }

    [Fact]
    public void OperatorCases_AreBoundedAboveByTheArityOfTheDescriptor()
    {
        var definitions = Compose().GetProperty("$defs");
        foreach (var descriptor in ExpressionOperators.Descriptors)
        {
            var list = definitions.GetProperty("op." + descriptor.Name).GetProperty("properties").GetProperty(descriptor.Name);
            Assert.Equal("array", list.GetProperty("type").GetString());
            Assert.False(list.TryGetProperty("minItems", out _), descriptor.Name);
            Assert.Equal(descriptor.MaxArity is { } max ? max + (descriptor.HasOptions ? 1 : 0) : (int?)null,
                list.TryGetProperty("maxItems", out var upper) ? upper.GetInt32() : null);
        }
    }

    [Fact]
    public void OptionsObjects_AreClosed_TypedAndSharedByOperatorsWithTheSameOptions()
    {
        var definitions = Compose().GetProperty("$defs");

        var ignoreCase = definitions.GetProperty("options.ignoreCase");
        Assert.False(ignoreCase.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("boolean", ignoreCase.GetProperty("properties").GetProperty("ignoreCase").GetProperty("type").GetString());
        foreach (var name in new[] { "equals", "notEquals", "gt", "gte", "lt", "lte", "startsWith", "endsWith" })
            Assert.Contains("#/$defs/options.ignoreCase", definitions.GetProperty("op." + name).GetRawText(), StringComparison.Ordinal);
        var matches = definitions.GetProperty("options.options").GetProperty("properties").GetProperty("options");
        // A comma list in Graph is a list of its values in the schema.
        Assert.Equal("array", matches.GetProperty("type").GetString());
        Assert.Equal("string", matches.GetProperty("items").GetProperty("type").GetString());
        Assert.Contains("multiline", matches.GetProperty("items").GetProperty("enum").EnumerateArray().Select(static v => v.GetString()));
    }

    [Fact]
    public void Minimal_IsThePlainJsonPlan_AndTheDefault()
    {
        var minimal = ToolGraphSchema.Compose(Base);

        Assert.Equal(minimal.GetRawText(), ToolGraphSchema.Compose(Base, mode: ToolGraphSchemaMode.Minimal).GetRawText());
        Assert.Equal(
            """{"type":"object","properties":{"steps":{"type":"array","items":{"type":"object"}},"maxConcurrency":{"type":"integer"},"timeout":{"type":"string"}},"required":["steps"]}""",
            minimal.GetRawText());
        var text = minimal.GetRawText();
        Assert.DoesNotContain("$defs", text, StringComparison.Ordinal);
        Assert.DoesNotContain("description", text, StringComparison.Ordinal);
        Assert.DoesNotContain("x-", text, StringComparison.Ordinal);
        // The plan the model writes as a plain object is what the schema describes; the checker binds it with the generated contract.
        Assert.True(MiniJsonSchema.IsValid(minimal, minimal, """{"steps":[{"call":"a"},{"value":1}],"timeout":"5s"}"""));
        Assert.False(MiniJsonSchema.IsValid(minimal, minimal, """{"steps":"text"}"""));
    }

    [Fact]
    public void Full_LeavesEveryDescriptionOutUnlessAskedFor()
    {
        var bare = ToolGraphSchema.Compose(Base, mode: ToolGraphSchemaMode.Full);
        var described = ToolGraphSchema.Compose(Base, includeDescriptions: true, mode: ToolGraphSchemaMode.Full);

        Assert.DoesNotContain("\"description\":", bare.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("\"description\":", described.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("$defs", bare.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void Descriptions_CanBeLeftOut()
    {
        var with = Compose(descriptions: true).GetProperty("$defs");
        var without = Compose(descriptions: false).GetProperty("$defs");

        Assert.Equal(ExpressionOperators.Descriptor("add")!.Description, with.GetProperty("op.add").GetProperty("description").GetString());
        Assert.False(without.GetProperty("op.add").TryGetProperty("description", out _));
        Assert.False(without.GetProperty("options.ignoreCase").GetProperty("properties").GetProperty("ignoreCase").TryGetProperty("description", out _));
        Assert.True(Compose(descriptions: false).GetRawText().Length < Compose(descriptions: true).GetRawText().Length);
    }

    [Fact]
    public void HostFunctions_AreAppendedWithTheirArity()
    {
        var registry = ExpressionRegistry.Create([new RiskAbove(), new Variadic()]);
        var composed = Compose(registry.Functions);
        var definitions = composed.GetProperty("$defs");

        var risk = definitions.GetProperty("op.riskAbove").GetProperty("properties").GetProperty("riskAbove");
        Assert.False(risk.TryGetProperty("minItems", out _));
        Assert.Equal(2, risk.GetProperty("maxItems").GetInt32());
        Assert.False(definitions.GetProperty("op.scoreOf").GetProperty("properties").GetProperty("scoreOf").TryGetProperty("maxItems", out _));
        Assert.Equal(["op.riskAbove", "op.scoreOf"], definitions.EnumerateObject().Select(static d => d.Name).Where(static name => name is "op.riskAbove" or "op.scoreOf"));
        // appended after the built-in operators, before the literal case
        var cases = definitions.GetProperty("expression").GetProperty("anyOf").EnumerateArray().Select(static c => c.TryGetProperty("$ref", out var r) ? r.GetString() : null).ToList();
        Assert.Equal(["#/$defs/op.riskAbove", "#/$defs/op.scoreOf", "#/$defs/literal"], cases[^3..]);

        Assert.True(MiniJsonSchema.IsValid(composed, "expression", """{"riskAbove":["${t.risk}",7]}"""));
        Assert.True(MiniJsonSchema.IsValid(composed, "expression", """{"scoreOf":[]}"""));
        Assert.True(MiniJsonSchema.IsValid(composed, "expression", """{"all":[{"riskAbove":["${t.risk}",{"add":[1,2]}]},{"scoreOf":[1,2,3,4]}]}"""));
        Assert.True(MiniJsonSchema.IsValid(composed, "expression", """{"riskAbove":["${t.risk}"]}""")); // the minimum count is the checker's
        Assert.False(MiniJsonSchema.IsValid(composed, "expression", """{"riskAbove":["${t.risk}",7,8]}"""));
        Assert.False(MiniJsonSchema.IsValid(Compose(), "expression", """{"riskAbove":["${t.risk}",7]}"""));
    }

    [Fact]
    public void HostFunctions_MayNotTakeAnOperatorName()
    {
        var clash = new FakeFunction("equals");

        Assert.Throws<ArgumentException>(() => Compose([clash]));
        Assert.Throws<ArgumentException>(() => Compose([new FakeFunction("twin"), new FakeFunction("twin")]));
        Assert.Throws<ArgumentException>(() => ExpressionRegistry.Create([clash]));
    }

    private sealed class FakeFunction(string name) : IGraphFunction
    {
        public OperatorDescriptor Descriptor { get; } = new(name, OperatorCategory.Function, 0, 0, [], ExpressionTypes.Boolean, false, false, null, "", [], [], []);

        public JsonElement Invoke(GraphFunctionContext context) => JsonDocument.Parse("true").RootElement.Clone();
    }

    [Fact]
    public void TheComposedSchema_KeepsTheStrictModeInvariants()
    {
        var composed = Compose([new RiskAbove()]);
        var problems = new List<string>();
        Audit(composed, "$", problems);

        Assert.Empty(problems);
    }

    // No prefixItems; objects with properties are closed; no keyword beside $ref except in the generated base; arrays of
    // operator cases are bounded when the operator is.
    private static void Audit(JsonElement node, string path, List<string> problems)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                var names = node.EnumerateObject().Select(static p => p.Name).ToList();
                if (names.Contains("prefixItems"))
                    problems.Add(path + " uses prefixItems");
                if (names.Any(static name => name.StartsWith("x-", StringComparison.Ordinal)))
                    problems.Add(path + " has an x- keyword");
                if (names.Contains("$ref") && names.Count != 1)
                    problems.Add(path + " has keywords beside $ref");
                if (names.Contains("properties") && path.Contains(".$defs.op.", StringComparison.Ordinal) &&
                    (!node.TryGetProperty("additionalProperties", out var closed) || closed.ValueKind != JsonValueKind.False))
                    problems.Add(path + " is not closed");
                foreach (var property in node.EnumerateObject())
                    Audit(property.Value, path + "." + property.Name, problems);
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in node.EnumerateArray())
                    Audit(item, $"{path}[{index++}]", problems);
                break;
        }
    }

    private static void References(JsonElement node, List<string> found)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in node.EnumerateObject())
            {
                if (property.Name == "$ref")
                    found.Add(property.Value.GetString()!);
                else
                    References(property.Value, found);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
                References(item, found);
        }
    }
}
