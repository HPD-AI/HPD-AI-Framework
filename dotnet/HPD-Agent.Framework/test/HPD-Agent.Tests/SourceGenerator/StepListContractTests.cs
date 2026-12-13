using System.Reflection;
using System.Text.Json;
using HPD.Agent.SourceGenerator.SourceGeneration;
using Microsoft.CodeAnalysis;

namespace HPD.Agent.Tests.SourceGenerator;

/// <summary>
/// End-to-end tests of a miniature step-list DSL declared with key-discriminated unions,
/// recursive contracts and an opaque JSON value, bound by the generated input contract.
/// </summary>
public sealed class StepListContractTests
{
    internal const string StepListSource = """
        using System.Collections.Generic;
        using System.ComponentModel;
        using System.Text.Json;
        using System.Text.Json.Serialization;
        using HPD.Agent;

        namespace StepList;

        [AIInputContract]
        public sealed partial record Plan
        {
            public required IReadOnlyList<Step> Steps { get; init; }
        }

        [AIKeyedUnion]
        [AIRecursiveContract(MaxDepth = 4)]
        [JsonDerivedType(typeof(ToolStep))]
        [JsonDerivedType(typeof(DataStep))]
        [JsonDerivedType(typeof(GroupStep))]
        [JsonDerivedType(typeof(ChooseStep))]
        public abstract record Step
        {
            [Description("Name used by later references.")]
            public string? Id { get; init; }
            public IReadOnlyList<string>? After { get; init; }
            public Condition? When { get; init; }
        }

        public sealed record ToolStep : Step
        {
            [AIUnionKey, Description("Tool to call.")]
            public required string Call { get; init; }

            [AIJsonValue, Description("Arguments in the called tool's own schema.")]
            public JsonElement? Args { get; init; }
        }

        public sealed record DataStep : Step
        {
            [AIUnionKey]
            public required Reference From { get; init; }
            public int? Take { get; init; }
        }

        public sealed record GroupStep : Step
        {
            [AIUnionKey]
            public required IReadOnlyList<Step> Steps { get; init; }
            public bool? Parallel { get; init; }
        }

        public sealed record ChooseStep : Step
        {
            [AIUnionKey]
            public required IReadOnlyList<Branch> Choose { get; init; }
        }

        public sealed record Branch
        {
            public Condition? When { get; init; }
            public bool? Otherwise { get; init; }
            public required IReadOnlyList<Step> Steps { get; init; }
        }

        public sealed record Reference
        {
            public required string Ref { get; init; }
        }

        [AIKeyedUnion]
        [AIRecursiveContract(MaxDepth = 3)]
        [JsonDerivedType(typeof(AllCondition))]
        [JsonDerivedType(typeof(AnyCondition))]
        [JsonDerivedType(typeof(NotCondition))]
        [JsonDerivedType(typeof(UpstreamCondition))]
        [JsonDerivedType(typeof(CustomCondition))]
        [JsonDerivedType(typeof(EqualsCondition))]
        [JsonDerivedType(typeof(GtCondition))]
        [JsonDerivedType(typeof(InCondition))]
        [JsonDerivedType(typeof(ExistsCondition))]
        public abstract record Condition;

        public sealed record AllCondition : Condition
        {
            [AIUnionKey] public required IReadOnlyList<Condition> All { get; init; }
        }

        public sealed record AnyCondition : Condition
        {
            [AIUnionKey] public required IReadOnlyList<Condition> Any { get; init; }
        }

        public sealed record NotCondition : Condition
        {
            [AIUnionKey] public required Condition Not { get; init; }
        }

        public sealed record UpstreamCondition : Condition
        {
            [AIUnionKey] public required string Upstream { get; init; }
        }

        public sealed record CustomCondition : Condition
        {
            [AIUnionKey] public required string Condition { get; init; }
            [AIJsonValue] public JsonElement? Args { get; init; }
        }

        // The operator-key form: each operator is a case whose one key is the operator and whose value is its operand
        // list. The union is closed: there is no free key. The operands are raw JSON here; a typed literal-or-expression
        // operand needs the expression registry, which appends host operators to this list of cases at build time.
        public sealed record EqualsCondition : Condition
        {
            [AIUnionKey, AIJsonValue, JsonPropertyName("equals")] public required JsonElement Operands { get; init; }
        }

        public sealed record GtCondition : Condition
        {
            [AIUnionKey, AIJsonValue, JsonPropertyName("gt")] public required JsonElement Operands { get; init; }
        }

        public sealed record InCondition : Condition
        {
            [AIUnionKey, AIJsonValue, JsonPropertyName("in")] public required JsonElement Operands { get; init; }
        }

        public sealed record ExistsCondition : Condition
        {
            [AIUnionKey, AIJsonValue, JsonPropertyName("exists")] public required JsonElement Operands { get; init; }
        }
        """;

    private static readonly Lazy<IAIInputContract> Contract = new(() =>
    {
        var assembly = GeneratedContractAssembly.Load(StepListSource, new AIInputContractSourceGenerator().AsSourceGenerator());
        var plan = assembly.GetType("StepList.Plan", throwOnError: true)!;
        return (IAIInputContract)plan.GetProperty("AIContract", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
    });

    private const string ValidPlan = """
        {"steps":[
          {"id":"open","call":"SearchIssues","args":{"query":"login bug","state":"open"}},
          {"id":"top","from":{"ref":"open.items"},"take":5},
          {"steps":[
             {"call":"Ping"},
             {"choose":[
               {"when":{"all":[{"equals":["${build.status}","succeeded"]},{"not":{"exists":["${build.flaky}"]}}]},
                "steps":[{"call":"GetTestResults","args":[1,2,3]}]},
               {"otherwise":true,"steps":[{"call":"GetBuildLogs","args":null}]}]}],
           "parallel":true,
           "when":{"any":[{"exists":["${top}"]},{"upstream":"allDone"}]}}
        ]}
        """;

    [Fact]
    public void ValidPlan_BindsNestedGroupsBranchesConditionsAndRawArguments()
    {
        var result = Bind(ValidPlan);

        Assert.Empty(result.Errors);
        // Tool results are serialized with [JsonDerivedType] cases and no discriminator, so the bound plan writes
        // back in the key-discriminated shape it was read from.
        var written = JsonSerializer.SerializeToElement(result.Value, result.Value!.GetType(), HPDToolArgumentBinder.DefaultSerializerOptions);
        var steps = written.GetProperty("steps");
        Assert.Equal("SearchIssues", steps[0].GetProperty("call").GetString());
        Assert.Equal("login bug", steps[0].GetProperty("args").GetProperty("query").GetString());
        Assert.Equal("open.items", steps[1].GetProperty("from").GetProperty("ref").GetString());
        Assert.Equal(5, steps[1].GetProperty("take").GetInt32());
        var group = steps[2];
        Assert.True(group.GetProperty("parallel").GetBoolean());
        var any = group.GetProperty("when").GetProperty("any");
        Assert.Equal("${top}", any[0].GetProperty("exists")[0].GetString());
        Assert.Equal("allDone", any[1].GetProperty("upstream").GetString());
        var choose = group.GetProperty("steps")[1].GetProperty("choose");
        var all = choose[0].GetProperty("when").GetProperty("all");
        Assert.Equal("${build.status}", all[0].GetProperty("equals")[0].GetString());
        Assert.Equal("succeeded", all[0].GetProperty("equals")[1].GetString());
        Assert.Equal("${build.flaky}", all[1].GetProperty("not").GetProperty("exists")[0].GetString());
        Assert.Equal([1, 2, 3], choose[0].GetProperty("steps")[0].GetProperty("args").EnumerateArray().Select(static item => item.GetInt32()));
        Assert.True(choose[1].GetProperty("otherwise").GetBoolean());
    }

    [Fact]
    public void RawArguments_AreDetachedFromTheSourceDocument()
    {
        AIFunctionBindingResult result;
        using (var document = JsonDocument.Parse("""{"steps":[{"call":"Echo","args":{"text":"hi"}}]}"""))
            result = Contract.Value.Bind(document.RootElement);

        var written = JsonSerializer.SerializeToElement(result.Value, result.Value!.GetType(), HPDToolArgumentBinder.DefaultSerializerOptions);
        Assert.Equal("hi", written.GetProperty("steps")[0].GetProperty("args").GetProperty("text").GetString());
    }

    [Fact]
    public void StepWithTwoKinds_NamesBothKeysAndThePath()
    {
        var error = SingleError("""{"steps":[{"call":"Ping"},{"call":"Ping","steps":[]}]}""");

        Assert.Equal("ambiguous_union_key", error.ErrorCode);
        Assert.Equal("steps[1]", error.Property);
        Assert.Equal(
            "Expected exactly one of the keys 'call', 'from', 'steps' or 'choose'; the object has 'call' and 'steps'. Keep only one of them.",
            error.ErrorMessage);
        Assert.Equal(["call", "from", "steps", "choose"], error.AllowedValues);
    }

    [Fact]
    public void StepWithNoKind_ListsTheCandidateKeys()
    {
        var error = SingleError("""{"steps":[{"steps":[{"id":"x","args":{}}]}]}""");

        Assert.Equal("missing_union_key", error.ErrorCode);
        Assert.Equal("steps[0].steps[0]", error.Property);
        Assert.Equal(
            "Expected exactly one of the keys 'call', 'from', 'steps' or 'choose'; the object has none of them.",
            error.ErrorMessage);
    }

    [Fact]
    public void UnknownFieldInACase_IsRejected()
    {
        var error = SingleError("""{"steps":[{"call":"Ping","tool":"Ping"}]}""");

        Assert.Equal("unknown_property", error.ErrorCode);
        Assert.Equal("steps[0].tool", error.Property);
    }

    [Fact]
    public void NullCaseKey_IsRejected()
    {
        var error = SingleError("""{"steps":[{"call":null}]}""");

        Assert.Equal("null_not_allowed", error.ErrorCode);
        Assert.Equal("steps[0].call", error.Property);
    }

    [Fact]
    public void GroupsNestedPastTheLimit_FailWithThePathOfTheTooDeepStep()
    {
        Assert.Empty(Bind(NestedGroups(4)).Errors);

        var error = SingleError(NestedGroups(5));

        Assert.Equal("max_depth_exceeded", error.ErrorCode);
        Assert.Equal("steps[0].steps[0].steps[0].steps[0].steps[0]", error.Property);
        Assert.Equal("This value is nested too deeply: at most 4 levels are allowed here.", error.ErrorMessage);
    }

    [Fact]
    public void ConditionDepth_IsCountedSeparatelyFromStepDepth()
    {
        var condition = """{"not":{"not":{"exists":["${a}"]}}}""";
        Assert.Empty(Bind($$"""{"steps":[{"steps":[{"steps":[{"steps":[{"call":"Ping","when":{{condition}}}]}]}]}]}""").Errors);

        var error = SingleError("""{"steps":[{"call":"Ping","when":{"not":{"not":{"not":{"exists":["${a}"]}}}}}]}""");
        Assert.Equal("max_depth_exceeded", error.ErrorCode);
        Assert.Equal("steps[0].when.not.not.not", error.Property);
    }

    [Theory]
    [InlineData("""{"equals":["${build.status}","succeeded"]}""", "equals")]
    [InlineData("""{"gt":["${a.count}","${b.count}"]}""", "gt")]
    [InlineData("""{"gt":[{"add":["${a.count}","${b.count}"]},10]}""", "gt")]
    [InlineData("""{"in":["${build.status}",["failed","cancelled"]]}""", "in")]
    [InlineData("""{"exists":["${x}"]}""", "exists")]
    [InlineData("""{"equals":[null,{"k":1},false,3]}""", "equals")]
    [InlineData("""{"in":[]}""", "in")]
    [InlineData("""{"gt":5}""", "gt")]
    [InlineData("""{"all":[]}""", "all")]
    [InlineData("""{"any":[{"equals":[1,2]}]}""", "any")]
    [InlineData("""{"not":{"in":[1,[1]]}}""", "not")]
    [InlineData("""{"upstream":"oneSuccess"}""", "upstream")]
    [InlineData("""{"condition":"IsWeekend"}""", "condition")]
    public void OperatorKey_SelectsItsCaseAndTheOperandsRoundTrip(string condition, string key)
    {
        var written = WrittenWhen(condition);

        Assert.Single(written.EnumerateObject().Where(property => property.Name == key));
        using var expected = JsonDocument.Parse(condition);
        Assert.True(JsonElement.DeepEquals(written, expected.RootElement), written.GetRawText());
    }

    [Fact]
    public void ReservedKeyWithItsOwnCompanionMember_IsNotAmbiguous()
    {
        var written = WrittenWhen("""{"condition":"IsWeekend","args":{"zone":"utc"}}""");

        Assert.Equal("IsWeekend", written.GetProperty("condition").GetString());
        Assert.Equal("utc", written.GetProperty("args").GetProperty("zone").GetString());
    }

    [Fact]
    public void ConditionsNestInsideAllAnyAndNot()
    {
        var written = WrittenWhen("""{"all":[{"equals":[1,2]},{"any":[{"in":[1,[1,2]]},{"upstream":"allDone"}]},{"not":{"exists":["${c}"]}}]}""");

        var all = written.GetProperty("all");
        Assert.Equal(2, all[0].GetProperty("equals")[1].GetInt32());
        Assert.Equal("in", all[1].GetProperty("any")[0].EnumerateObject().Single().Name);
        Assert.Equal("exists", all[2].GetProperty("not").EnumerateObject().Single().Name);
    }

    [Fact]
    public void Conditions_CountTowardTheConditionDepthLimit()
    {
        Assert.Empty(Bind("""{"steps":[{"call":"Ping","when":{"not":{"not":{"equals":[1,1]}}}}]}""").Errors);

        var error = SingleError("""{"steps":[{"call":"Ping","when":{"not":{"not":{"not":{"equals":[1,1]}}}}}]}""");
        Assert.Equal("max_depth_exceeded", error.ErrorCode);
    }

    [Fact]
    public void OperatorConditions_WorkInBranchConditionsToo()
    {
        var result = Bind("""{"steps":[{"choose":[{"when":{"gt":["${x}",1]},"steps":[{"call":"A"}]},{"when":{"all":[{"in":["${y}",[1]]}]},"steps":[{"call":"C"}]},{"otherwise":true,"steps":[{"call":"B"}]}]}]}""");

        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData("""{"build.status":"succeeded"}""")]
    [InlineData("""{"build.status":{"in":["failed","cancelled"]}}""")]
    [InlineData("""{"a":1,"b":2}""")]
    [InlineData("""{"":"x"}""")]
    [InlineData("""{"Equals":[1,2]}""")]
    public void FreeKey_IsRejectedByTheGeneratedBinder_ListingTheAllowedKeys(string condition)
    {
        var error = SingleError($$"""{"steps":[{"call":"Ping","when":{{condition}}}]}""");

        Assert.Equal("missing_union_key", error.ErrorCode);
        Assert.Equal("steps[0].when", error.Property);
        Assert.Equal(
            "Expected exactly one of the keys 'all', 'any', 'not', 'upstream', 'condition', 'equals', 'gt', 'in' or 'exists'; the object has none of them.",
            error.ErrorMessage);
        Assert.Equal(["all", "any", "not", "upstream", "condition", "equals", "gt", "in", "exists"], error.AllowedValues);
    }

    [Fact]
    public void EmptyConditionObject_IsRejected()
    {
        var error = SingleError("""{"steps":[{"call":"Ping","when":{}}]}""");

        Assert.Equal("missing_union_key", error.ErrorCode);
        Assert.Equal("steps[0].when", error.Property);
    }

    [Theory]
    [InlineData("""{"equals":[1,2],"build.status":"x"}""", "unknown_property", "steps[0].when.build.status")]
    [InlineData("""{"all":[],"build.status":"ok"}""", "unknown_property", "steps[0].when.build.status")]
    [InlineData("""{"gt":[1,2],"equals":[1,2]}""", "ambiguous_union_key", "steps[0].when")]
    [InlineData("""{"all":[],"not":{"equals":[1,1]}}""", "ambiguous_union_key", "steps[0].when")]
    [InlineData("""{"condition":"X","equals":[1,2]}""", "ambiguous_union_key", "steps[0].when")]
    public void OperatorKeyMixedWithAnotherKey_IsRejected(string condition, string code, string property)
    {
        var error = SingleError($$"""{"steps":[{"call":"Ping","when":{{condition}}}]}""");

        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(property, error.Property);
    }

    [Fact]
    public void ErrorsInsideNestedConditions_CarryTheFullPath()
    {
        var error = SingleError("""{"steps":[{"call":"Ping","when":{"all":[{"equals":[1,1]},{"not":{"b":{"nope":1}}}]}}]}""");

        Assert.Equal("missing_union_key", error.ErrorCode);
        Assert.Equal("steps[0].when.all[1].not", error.Property);
    }

    [Fact]
    public void Schema_PublishesAClosedOneOfOfOneKeyObjects()
    {
        var condition = Contract.Value.JsonSchema.GetProperty("$defs").GetProperty("Condition").GetProperty("oneOf");
        var keys = new[] { "all", "any", "not", "upstream", "condition", "equals", "gt", "in", "exists" };

        Assert.Equal(keys, condition.EnumerateArray().Select(branch => branch.GetProperty("required")[0].GetString()!));
        Assert.All(condition.EnumerateArray(), branch =>
        {
            Assert.Equal("object", branch.GetProperty("type").GetString());
            Assert.False(branch.GetProperty("additionalProperties").GetBoolean());
            Assert.False(branch.TryGetProperty("propertyNames", out _));
            Assert.False(branch.TryGetProperty("minProperties", out _));
        });
        // Snapshot of one operator case: this is exactly what goes to the providers.
        Assert.Equal(
            """{"additionalProperties":false,"properties":{"equals":{}},"required":["equals"],"type":"object"}""",
            Compact(condition[5]));
    }

    [Fact]
    public void CanonicalTwin_BuiltFromTheEmittedSchema_AcceptsAndRejectsTheSameShapes()
    {
        var twin = CanonicalJsonInputContract.Create(Contract.Value.JsonSchema);

        var good = BindWith(twin, ValidPlan);
        Assert.Empty(good.Errors);
        using (var expected = JsonDocument.Parse(ValidPlan))
            Assert.True(JsonElement.DeepEquals(good.EffectiveJson, expected.RootElement));

        // The recursion limit is enforced by the generated binder; the canonical twin bounds nesting separately.
        foreach (var (condition, code, property) in new[]
        {
            ("""{"build.status":"x"}""", "missing_union_key", "steps[0].when"),
            ("""{"build.status":{"equals":1}}""", "missing_union_key", "steps[0].when"),
            ("""{"a":1,"b":2}""", "missing_union_key", "steps[0].when"),
            ("""{}""", "missing_union_key", "steps[0].when"),
            ("""{"not":{"equals":[1,1]},"all":[]}""", "ambiguous_union_key", "steps[0].when"),
            ("""{"equals":[1,1],"build.status":"x"}""", "unknown_property", "steps[0].when.build.status"),
            ("""{"all":[{"x":1}]}""", "missing_union_key", "steps[0].when.all[0]"),
        })
        {
            var error = Assert.Single(BindWith(twin, $$"""{"steps":[{"call":"Ping","when":{{condition}}}]}""").Errors);
            Assert.Equal(code, error.ErrorCode);
            Assert.Equal(property, error.Property);
        }
    }

    [Fact]
    public void CanonicalTwin_ReportsWhichBranchFailed_NotOnlyTheJsonKind()
    {
        // "when" is nullable, so its schema is an anyOf of the condition definition and null; a free key must be
        // reported as the union error, not as "expected null".
        var twin = CanonicalJsonInputContract.Create(Contract.Value.JsonSchema);

        var error = Assert.Single(BindWith(twin, """{"steps":[{"call":"Ping","when":"x"}]}""").Errors);
        Assert.Equal("invalid_json_kind", error.ErrorCode);
        error = Assert.Single(BindWith(twin, """{"steps":[{"call":"Ping","when":{"build.status":"x"}}]}""").Errors);
        Assert.Equal("missing_union_key", error.ErrorCode);
    }

    [Fact]
    public void Schema_PublishesDefinitionsAndKeyRequiredBranches()
    {
        var schema = Contract.Value.JsonSchema;
        var definitions = schema.GetProperty("$defs");
        var steps = definitions.GetProperty("Step").GetProperty("oneOf");
        Assert.Equal(4, steps.GetArrayLength());
        Assert.Equal(["call", "from", "steps", "choose"], steps.EnumerateArray().Select(branch => branch.GetProperty("required")[0].GetString()!));
        Assert.All(steps.EnumerateArray(), branch => Assert.False(branch.GetProperty("additionalProperties").GetBoolean()));
        Assert.Equal("#/$defs/Step", schema.GetProperty("properties").GetProperty("steps").GetProperty("items").GetProperty("$ref").GetString());

        var tool = steps[0].GetProperty("properties");
        var args = tool.GetProperty("args");
        Assert.Equal(["description"], args.EnumerateObject().Select(static keyword => keyword.Name));
        Assert.Equal("Arguments in the called tool's own schema.", args.GetProperty("description").GetString());
        var when = tool.GetProperty("when").GetProperty("anyOf");
        Assert.Equal("#/$defs/Condition", when[0].GetProperty("$ref").GetString());
        Assert.Equal("null", when[1].GetProperty("type").GetString());
        Assert.Equal(9, definitions.GetProperty("Condition").GetProperty("oneOf").GetArrayLength());
        Assert.False(schema.GetRawText().Contains("\"$ref\":\"#/$defs/Step\",", StringComparison.Ordinal), "A reference must not carry sibling keywords.");
    }

    [Fact]
    public void JsonDomMemberWithoutOptIn_IsStillRejected()
    {
        var (_, diagnostics) = GeneratedContractAssembly.Generate("""
            using HPD.Agent;
            [AIInputContract]
            public sealed partial record Request(System.Text.Json.JsonElement Payload);
            """, new AIInputContractSourceGenerator().AsSourceGenerator());

        var diagnostic = Assert.Single(diagnostics, static diagnostic => diagnostic.Id == "HPDAI002");
        Assert.Contains("[AIJsonValue]", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    private static string NestedGroups(int depth)
    {
        var step = """{"call":"Ping"}""";
        for (var level = 1; level < depth; level++)
            step = $$"""{"steps":[{{step}}]}""";
        return $$"""{"steps":[{{step}}]}""";
    }

    private static string Compact(JsonElement value) => JsonSerializer.Serialize(value);

    private static JsonElement WrittenWhen(string condition)
    {
        var result = Bind($$"""{"steps":[{"call":"Ping","when":{{condition}}}]}""");
        Assert.Empty(result.Errors);
        var written = JsonSerializer.SerializeToElement(result.Value, result.Value!.GetType(), HPDToolArgumentBinder.DefaultSerializerOptions);
        return written.GetProperty("steps")[0].GetProperty("when");
    }

    private static AIFunctionBindingResult BindWith(IAIInputContract contract, string json)
    {
        using var document = JsonDocument.Parse(json);
        return contract.Bind(document.RootElement.Clone());
    }

    private static AIFunctionBindingResult Bind(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Contract.Value.Bind(document.RootElement.Clone());
    }

    private static ValidationError SingleError(string json) => Assert.Single(Bind(json).Errors);
}
