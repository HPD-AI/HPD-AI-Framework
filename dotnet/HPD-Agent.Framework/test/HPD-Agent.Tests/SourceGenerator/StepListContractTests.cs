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
        [JsonDerivedType(typeof(PathCondition))]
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

        // Canonical operator-key form: the key is the operator and the value is its operand list. The operands are
        // raw JSON here; a typed literal-or-expression operand needs the expression registry.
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

        public enum ConditionOperator { equals, notEquals, gt, exists, @in, contains }

        public sealed record PathCondition : Condition
        {
            [AIOpenKey, Description("The path to test.")]
            public required string Path { get; init; }

            [AIOpenKeyOperator("equals")]
            public required ConditionOperator Operator { get; init; }

            [AIOpenKeyValue]
            public required JsonElement Value { get; init; }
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
               {"when":{"all":[{"build.status":"succeeded"},{"not":{"build.flaky":{"exists":true}}}]},
                "steps":[{"call":"GetTestResults","args":[1,2,3]}]},
               {"otherwise":true,"steps":[{"call":"GetBuildLogs","args":null}]}]}],
           "parallel":true,
           "when":{"any":[{"top":{"exists":true}},{"upstream":"allDone"}]}}
        ]}
        """;

    [Fact]
    public void ValidPlan_BindsNestedGroupsBranchesConditionsAndRawArguments()
    {
        var result = Bind(ValidPlan);

        Assert.Empty(result.Errors);
        // Tool results are serialized with [JsonDerivedType] cases and no discriminator, so the bound plan writes
        // back in the key-discriminated shape it was read from. The open-key case is the exception: it writes its
        // members (path, operator, value), not the one-key wire form.
        var written = JsonSerializer.SerializeToElement(result.Value, result.Value!.GetType(), HPDToolArgumentBinder.DefaultSerializerOptions);
        var steps = written.GetProperty("steps");
        Assert.Equal("SearchIssues", steps[0].GetProperty("call").GetString());
        Assert.Equal("login bug", steps[0].GetProperty("args").GetProperty("query").GetString());
        Assert.Equal("open.items", steps[1].GetProperty("from").GetProperty("ref").GetString());
        Assert.Equal(5, steps[1].GetProperty("take").GetInt32());
        var group = steps[2];
        Assert.True(group.GetProperty("parallel").GetBoolean());
        var any = group.GetProperty("when").GetProperty("any");
        Assert.Equal("top", any[0].GetProperty("path").GetString());
        Assert.Equal("exists", any[0].GetProperty("operator").GetString());
        Assert.True(any[0].GetProperty("value").GetBoolean());
        Assert.Equal("allDone", any[1].GetProperty("upstream").GetString());
        var choose = group.GetProperty("steps")[1].GetProperty("choose");
        var all = choose[0].GetProperty("when").GetProperty("all");
        Assert.Equal("build.status", all[0].GetProperty("path").GetString());
        Assert.Equal("equals", all[0].GetProperty("operator").GetString());
        Assert.Equal("succeeded", all[0].GetProperty("value").GetString());
        Assert.Equal("build.flaky", all[1].GetProperty("not").GetProperty("path").GetString());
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
        var condition = """{"not":{"not":{"a":{"exists":true}}}}""";
        Assert.Empty(Bind($$"""{"steps":[{"steps":[{"steps":[{"steps":[{"call":"Ping","when":{{condition}}}]}]}]}]}""").Errors);

        var error = SingleError("""{"steps":[{"call":"Ping","when":{"not":{"not":{"not":{"a":{"exists":true}}}}}}]}""");
        Assert.Equal("max_depth_exceeded", error.ErrorCode);
        Assert.Equal("steps[0].when.not.not.not", error.Property);
    }

    [Theory]
    [InlineData("""{"build.status":"succeeded"}""", "build.status", "equals", "\"succeeded\"")]
    [InlineData("""{"a/b c":"x"}""", "a/b c", "equals", "\"x\"")]
    [InlineData("""{"":"x"}""", "", "equals", "\"x\"")]
    [InlineData("""{"n":3}""", "n", "equals", "3")]
    [InlineData("""{"flag":false}""", "flag", "equals", "false")]
    [InlineData("""{"n":null}""", "n", "equals", "null")]
    [InlineData("""{"tags":["a","b"]}""", "tags", "equals", "[\"a\",\"b\"]")]
    [InlineData("""{"build.status":{"in":["failed","cancelled"]}}""", "build.status", "in", "[\"failed\",\"cancelled\"]")]
    [InlineData("""{"a.count":{"gt":"${b.count}"}}""", "a.count", "gt", "\"${b.count}\"")]
    [InlineData("""{"labels":{"contains":"bug"}}""", "labels", "contains", "\"bug\"")]
    [InlineData("""{"x":{"equals":{"k":1}}}""", "x", "equals", """{"k":1}""")]
    [InlineData("""{"x":{"exists":true}}""", "x", "exists", "true")]
    public void PathKeyCondition_BindsAnyFreeKeyWithLiteralOrOneOperator(string condition, string path, string op, string value)
    {
        var written = WrittenWhen(condition);

        Assert.Equal(path, written.GetProperty("path").GetString());
        Assert.Equal(op, written.GetProperty("operator").GetString());
        Assert.Equal(value, Compact(written.GetProperty("value")));
    }

    [Theory]
    [InlineData("""{"all":[{"a":1}]}""", "all")]
    [InlineData("""{"any":[{"a":1}]}""", "any")]
    [InlineData("""{"not":{"a":1}}""", "not")]
    [InlineData("""{"upstream":"oneSuccess"}""", "upstream")]
    [InlineData("""{"condition":"IsWeekend","args":null}""", "condition")]
    [InlineData("""{"gt":["${a.count}","${b.count}"]}""", "gt")]
    [InlineData("""{"in":[{"gt":[1,2]},[1,2]]}""", "in")]
    [InlineData("""{"equals":[1,2]}""", "equals")]
    public void ReservedKeys_SelectTheirOwnCases(string condition, string key)
    {
        var written = WrittenWhen(condition);

        Assert.True(written.TryGetProperty(key, out _), written.GetRawText());
        Assert.False(written.TryGetProperty("path", out _), "A reserved key must not select the open-key case.");
    }

    [Fact]
    public void ShorthandAndCanonicalForms_MeanTheSameAndNestInEachOther()
    {
        var shorthand = WrittenWhen("""{"all":[{"n":{"gt":3}},{"not":{"s":"x"}}]}""");
        var canonical = WrittenWhen("""{"all":[{"gt":["${n}",3]},{"not":{"equals":["${s}","x"]}}]}""");

        Assert.Equal("n", shorthand.GetProperty("all")[0].GetProperty("path").GetString());
        Assert.Equal("gt", shorthand.GetProperty("all")[0].GetProperty("operator").GetString());
        Assert.Equal("${n}", canonical.GetProperty("all")[0].GetProperty("gt")[0].GetString());
        Assert.Equal("x", canonical.GetProperty("all")[1].GetProperty("not").GetProperty("equals")[1].GetString());
    }

    [Fact]
    public void OperatorKeys_NeverReadAsPaths()
    {
        // A one-key object whose key is an operator is canonical, so its value must be that operator's operand list.
        var operandOfAnyKind = WrittenWhen("""{"gt":5}""");
        Assert.True(operandOfAnyKind.TryGetProperty("gt", out _));
        Assert.False(operandOfAnyKind.TryGetProperty("path", out _));
        Assert.Equal("ambiguous_union_key", SingleError("""{"steps":[{"call":"Ping","when":{"gt":[1,2],"x":1}}]}""").ErrorCode);
    }

    [Fact]
    public void ReservedKeyWithAnotherKey_IsAmbiguous()
    {
        var error = SingleError("""{"steps":[{"call":"Ping","when":{"all":[],"build.status":"ok"}}]}""");

        Assert.Equal("ambiguous_union_key", error.ErrorCode);
        Assert.Equal("steps[0].when", error.Property);
        Assert.Equal(
            "Expected exactly one of the keys 'all', 'any', 'not', 'upstream', 'condition', 'equals', 'gt' or 'in', or one other key; the object has 'all' and 'build.status'. Keep only one of them.",
            error.ErrorMessage);
        Assert.Equal(["all", "any", "not", "upstream", "condition", "equals", "gt", "in"], error.AllowedValues);
    }

    [Fact]
    public void TwoFreeKeys_AreRejectedWithTheCountAndPath()
    {
        var error = SingleError("""{"steps":[{"call":"Ping","when":{"a":1,"b":2}}]}""");

        Assert.Equal("open_key_requires_one_key", error.ErrorCode);
        Assert.Equal("steps[0].when", error.Property);
        Assert.Equal("Expected an object with exactly one key; this one has 2.", error.ErrorMessage);
    }

    [Fact]
    public void NoKeys_ListsTheReservedKeysAndTheFreeKeyOption()
    {
        var error = SingleError("""{"steps":[{"call":"Ping","when":{}}]}""");

        Assert.Equal("missing_union_key", error.ErrorCode);
        Assert.Equal("steps[0].when", error.Property);
        Assert.Equal(
            "Expected exactly one of the keys 'all', 'any', 'not', 'upstream', 'condition', 'equals', 'gt' or 'in', or one other key; the object has no keys.",
            error.ErrorMessage);
    }

    [Fact]
    public void UnknownOperator_NamesTheOperatorKeysAndItsPath()
    {
        var error = SingleError("""{"steps":[{"call":"Ping","when":{"n":{"bogus":1}}}]}""");

        Assert.Equal("open_key_unknown_operator", error.ErrorCode);
        Assert.Equal("steps[0].when.n.bogus", error.Property);
        Assert.Equal(["equals", "notEquals", "gt", "exists", "in", "contains"], error.AllowedValues);
    }

    [Theory]
    [InlineData("""{"n":{"gt":1,"exists":true}}""", "steps[0].when.n")]
    [InlineData("""{"n":{}}""", "steps[0].when.n")]
    public void OperatorObjectWithoutExactlyOneKey_IsInvalid(string condition, string path)
    {
        var error = SingleError($$"""{"steps":[{"call":"Ping","when":{{condition}}}]}""");

        Assert.Equal("open_key_value_invalid", error.ErrorCode);
        Assert.Equal(path, error.Property);
    }

    [Fact]
    public void PathKeyConditions_NestInsideAllAnyAndNot()
    {
        var written = WrittenWhen("""{"all":[{"a":1},{"any":[{"b":{"in":[1,2]}}]},{"not":{"c":{"exists":true}}}]}""");

        var all = written.GetProperty("all");
        Assert.Equal("a", all[0].GetProperty("path").GetString());
        Assert.Equal("in", all[1].GetProperty("any")[0].GetProperty("operator").GetString());
        Assert.Equal("c", all[2].GetProperty("not").GetProperty("path").GetString());
    }

    [Fact]
    public void ErrorsInsideNestedPathKeyConditions_CarryTheFullPath()
    {
        var error = SingleError("""{"steps":[{"call":"Ping","when":{"all":[{"a":1},{"not":{"b":{"nope":1}}}]}}]}""");

        Assert.Equal("open_key_unknown_operator", error.ErrorCode);
        Assert.Equal("steps[0].when.all[1].not.b.nope", error.Property);
    }

    [Fact]
    public void PathKeyConditions_CountTowardTheConditionDepthLimit()
    {
        Assert.Empty(Bind("""{"steps":[{"call":"Ping","when":{"not":{"not":{"a":1}}}}]}""").Errors);

        var error = SingleError("""{"steps":[{"call":"Ping","when":{"not":{"not":{"not":{"a":1}}}}}]}""");
        Assert.Equal("max_depth_exceeded", error.ErrorCode);
    }

    [Fact]
    public void PathKeyCondition_WorksInBranchConditionsToo()
    {
        var result = Bind("""{"steps":[{"choose":[{"when":{"x":{"gt":1}},"steps":[{"call":"A"}]},{"otherwise":true,"steps":[{"call":"B"}]}]}]}""");

        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Schema_PublishesTheOpenKeyCaseWithStandardKeywords()
    {
        var condition = Contract.Value.JsonSchema.GetProperty("$defs").GetProperty("Condition").GetProperty("oneOf");

        Assert.Equal(9, condition.GetArrayLength());
        Assert.Equal(["all", "any", "not", "upstream", "condition", "equals", "gt", "in"], condition.EnumerateArray().Take(8).Select(branch => branch.GetProperty("required")[0].GetString()!));
        // Snapshot: this is exactly what goes to the providers. Keys are sorted by canonical normalization.
        Assert.Equal(
            """{"additionalProperties":{"anyOf":[{"type":"string"},{"type":"number"},{"type":"boolean"},{"type":"null"},{"items":{},"type":"array"},{"additionalProperties":{},"maxProperties":1,"minProperties":1,"propertyNames":{"enum":["equals","notEquals","gt","exists","in","contains"]},"type":"object"}]},"description":"The path to test.","maxProperties":1,"minProperties":1,"propertyNames":{"not":{"enum":["all","any","not","upstream","condition","equals","gt","in"]}},"type":"object"}""",
            Compact(condition[8]));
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
            ("""{"a":1,"b":2}""", "open_key_requires_one_key", "steps[0].when"),
            ("""{}""", "missing_union_key", "steps[0].when"),
            ("""{"not":{"a":1},"b":2}""", "ambiguous_union_key", "steps[0].when"),
            ("""{"n":{"bogus":1}}""", "open_key_unknown_operator", "steps[0].when.n.bogus"),
            ("""{"n":{"gt":1,"lt":2}}""", "open_key_value_invalid", "steps[0].when.n"),
        })
        {
            var error = Assert.Single(BindWith(twin, $$"""{"steps":[{"call":"Ping","when":{{condition}}}]}""").Errors);
            Assert.Equal(code, error.ErrorCode);
            Assert.Equal(property, error.Property);
        }
    }

    [Fact]
    public void CanonicalTwin_BuiltFromAHandWrittenSchema_BindsAnOpenKeyUnion()
    {
        var twin = CanonicalJsonInputContract.Create(JsonDocument.Parse("""
            {"type":"object","additionalProperties":false,"required":["when"],"properties":{"when":{"oneOf":[
              {"type":"object","additionalProperties":false,"required":["not"],"properties":{"not":{"type":"string"}}},
              {"type":"object","minProperties":1,"maxProperties":1,"propertyNames":{"not":{"enum":["not"]}},
               "additionalProperties":{"anyOf":[{"type":"string"},{"type":"number"}]}}]}}}
            """).RootElement);

        Assert.Empty(BindWith(twin, """{"when":{"not":"x"}}""").Errors);
        Assert.Empty(BindWith(twin, """{"when":{"free":"x"}}""").Errors);
        Assert.Empty(BindWith(twin, """{"when":{"free":2}}""").Errors);
        Assert.Equal("open_key_requires_one_key", Assert.Single(BindWith(twin, """{"when":{"a":1,"b":2}}""").Errors).ErrorCode);
        Assert.Equal("ambiguous_union_key", Assert.Single(BindWith(twin, """{"when":{"not":"x","b":2}}""").Errors).ErrorCode);
        Assert.Equal("invalid_json_kind", Assert.Single(BindWith(twin, """{"when":{"free":true}}""").Errors).ErrorCode);
    }

    [Theory]
    [InlineData("""{"type":"object","additionalProperties":false,"properties":{"w":{"type":"object","propertyNames":{"enum":["a"]},"additionalProperties":{}}}}""")]
    [InlineData("""{"type":"object","additionalProperties":false,"properties":{"w":{"type":"object","minProperties":1,"maxProperties":1,"propertyNames":{"pattern":"x"},"additionalProperties":{}}}}""")]
    [InlineData("""{"type":"object","additionalProperties":false,"properties":{"w":{"type":"object","minProperties":1,"maxProperties":1,"propertyNames":{"enum":["a"]},"additionalProperties":true}}}""")]
    public void CanonicalTwin_RejectsMalformedOpenKeySchemas(string schema)
    {
        Assert.Throws<InvalidDataException>(() => CanonicalJsonInputContract.Create(JsonDocument.Parse(schema).RootElement));
    }

    [Theory]
    [InlineData("OpenKey missing operator", """
        [AIKeyedUnion][JsonDerivedType(typeof(A))][JsonDerivedType(typeof(P))]
        public abstract record C;
        public sealed record A : C { [AIUnionKey] public required string Alpha { get; init; } }
        public sealed record P : C { [AIOpenKey] public required string Path { get; init; } [AIOpenKeyValue] public required System.Text.Json.JsonElement Value { get; init; } }
        """)]
    [InlineData("literal operator not in enum", """
        public enum Op { equals }
        [AIKeyedUnion][JsonDerivedType(typeof(A))][JsonDerivedType(typeof(P))]
        public abstract record C;
        public sealed record A : C { [AIUnionKey] public required string Alpha { get; init; } }
        public sealed record P : C { [AIOpenKey] public required string Path { get; init; } [AIOpenKeyOperator("missing")] public required Op Operator { get; init; } [AIOpenKeyValue] public required System.Text.Json.JsonElement Value { get; init; } }
        """)]
    [InlineData("two open-key cases", """
        public enum Op { equals }
        [AIKeyedUnion][JsonDerivedType(typeof(A))][JsonDerivedType(typeof(P))][JsonDerivedType(typeof(Q))]
        public abstract record C;
        public sealed record A : C { [AIUnionKey] public required string Alpha { get; init; } }
        public sealed record P : C { [AIOpenKey] public required string Path { get; init; } [AIOpenKeyOperator("equals")] public required Op Operator { get; init; } [AIOpenKeyValue] public required System.Text.Json.JsonElement Value { get; init; } }
        public sealed record Q : C { [AIOpenKey] public required string Path { get; init; } [AIOpenKeyOperator("equals")] public required Op Operator { get; init; } [AIOpenKeyValue] public required System.Text.Json.JsonElement Value { get; init; } }
        """)]
    [InlineData("extra member", """
        public enum Op { equals }
        [AIKeyedUnion][JsonDerivedType(typeof(A))][JsonDerivedType(typeof(P))]
        public abstract record C;
        public sealed record A : C { [AIUnionKey] public required string Alpha { get; init; } }
        public sealed record P : C { [AIOpenKey] public required string Path { get; init; } [AIOpenKeyOperator("equals")] public required Op Operator { get; init; } [AIOpenKeyValue] public required System.Text.Json.JsonElement Value { get; init; } public string? Extra { get; init; } }
        """)]
    public void InvalidOpenKeyDeclarations_AreBuildErrors(string name, string types)
    {
        var (_, diagnostics) = GeneratedContractAssembly.Generate($$"""
            using System.Text.Json.Serialization;
            using HPD.Agent;
            {{types}}
            [AIInputContract]
            public sealed partial record Request(C Condition);
            """, new AIInputContractSourceGenerator().AsSourceGenerator());

        Assert.True(diagnostics.Any(static diagnostic => diagnostic.Id == "HPDAI010"), name);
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
