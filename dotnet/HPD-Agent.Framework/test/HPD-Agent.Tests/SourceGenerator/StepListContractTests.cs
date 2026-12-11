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
        [JsonDerivedType(typeof(EqualsCondition))]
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

        public sealed record EqualsCondition : Condition
        {
            public required string Ref { get; init; }

            [AIUnionKey, AIJsonValue, JsonPropertyName("equals")]
            public required JsonElement Expected { get; init; }
        }

        public sealed record ExistsCondition : Condition
        {
            public required string Ref { get; init; }
            [AIUnionKey] public required bool Exists { get; init; }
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
               {"when":{"all":[{"ref":"build.status","equals":"succeeded"},{"not":{"ref":"build.flaky","exists":true}}]},
                "steps":[{"call":"GetTestResults","args":[1,2,3]}]},
               {"otherwise":true,"steps":[{"call":"GetBuildLogs","args":null}]}]}],
           "parallel":true,
           "when":{"any":[{"ref":"top","exists":true}]}}
        ]}
        """;

    [Fact]
    public void ValidPlan_BindsNestedGroupsBranchesConditionsAndRawArguments()
    {
        var result = Bind(ValidPlan);

        Assert.Empty(result.Errors);
        // Tool results are serialized with [JsonDerivedType] cases and no discriminator, so the
        // bound plan writes back in the same key-discriminated shape it was read from.
        var written = JsonSerializer.SerializeToElement(result.Value, result.Value!.GetType(), HPDToolArgumentBinder.DefaultSerializerOptions);
        var steps = written.GetProperty("steps");
        Assert.Equal("SearchIssues", steps[0].GetProperty("call").GetString());
        Assert.Equal("login bug", steps[0].GetProperty("args").GetProperty("query").GetString());
        Assert.Equal("open.items", steps[1].GetProperty("from").GetProperty("ref").GetString());
        Assert.Equal(5, steps[1].GetProperty("take").GetInt32());
        var group = steps[2];
        Assert.True(group.GetProperty("parallel").GetBoolean());
        Assert.Equal("top", group.GetProperty("when").GetProperty("any")[0].GetProperty("ref").GetString());
        var choose = group.GetProperty("steps")[1].GetProperty("choose");
        var all = choose[0].GetProperty("when").GetProperty("all");
        Assert.Equal("succeeded", all[0].GetProperty("equals").GetString());
        Assert.True(all[1].GetProperty("not").GetProperty("exists").GetBoolean());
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
    public void ConditionWithTwoOperators_IsRejectedAtItsPath()
    {
        var error = SingleError("""{"steps":[{"call":"Ping","when":{"ref":"a","equals":1,"exists":true}}]}""");

        Assert.Equal("ambiguous_union_key", error.ErrorCode);
        Assert.Equal("steps[0].when", error.Property);
        Assert.Contains("'equals' and 'exists'", error.ErrorMessage, StringComparison.Ordinal);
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
        var condition = """{"not":{"not":{"ref":"a","exists":true}}}""";
        Assert.Empty(Bind($$"""{"steps":[{"steps":[{"steps":[{"steps":[{"call":"Ping","when":{{condition}}}]}]}]}]}""").Errors);

        var error = SingleError("""{"steps":[{"call":"Ping","when":{"not":{"not":{"not":{"ref":"a","exists":true}}}}}]}""");
        Assert.Equal("max_depth_exceeded", error.ErrorCode);
        Assert.Equal("steps[0].when.not.not.not", error.Property);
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
        Assert.Equal(5, definitions.GetProperty("Condition").GetProperty("oneOf").GetArrayLength());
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

    private static AIFunctionBindingResult Bind(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Contract.Value.Bind(document.RootElement.Clone());
    }

    private static ValidationError SingleError(string json) => Assert.Single(Bind(json).Errors);
}
