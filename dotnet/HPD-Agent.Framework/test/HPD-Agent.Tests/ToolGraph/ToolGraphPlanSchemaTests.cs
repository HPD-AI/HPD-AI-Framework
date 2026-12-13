using System.Text.Json;
using HPD.Agent.ToolGraph;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>The plan DSL as source-generated contracts: the emitted schema and the generated binder.</summary>
public sealed class ToolGraphPlanSchemaTests
{
    // The 048 section 4.6 example in the current syntax (fields renamed to what the test tools return).
    internal const string Example = """
        {"steps":[
          {"id":"open","call":"SearchIssues","args":{"query":"login bug","state":"open"}},
          {"id":"build","call":"GetBuildStatus","args":{"buildId":"build-42"},"show":["status"]},
          {"id":"top","from":"${open.items}","sort":"-title","take":5,"pick":["id","title"]},
          {"choose":[
            {"when":{"equals":["${build.status}","Succeeded"]},
             "steps":[{"call":"GetTestResults","args":{"buildId":"build-42"},"show":["passed","failed"]}]},
            {"otherwise":true,
             "steps":[{"call":"GetBuildLogs","args":{"buildId":"build-42","tail":200},"show":["text"]}]}]},
          {"each":"${top}","as":"issue","maxConcurrency":3,
           "call":"AddComment","args":{"id":"${issue.id}","text":"${issue.title}: linked to build-42"}}
        ]}
        """;

    private static JsonElement Schema => ToolGraphPlan.AIContract.JsonSchema;

    private static string[] Keys(JsonElement union) =>
        union.GetProperty("oneOf").EnumerateArray().Select(static branch => branch.GetProperty("required")[0].GetString()!).ToArray();

    [Fact]
    public void Schema_HasTheRootFieldsAndTheStepUnionKeys()
    {
        Assert.Equal(["maxConcurrency", "steps", "timeout"], Schema.GetProperty("properties").EnumerateObject().Select(static p => p.Name).Order());
        Assert.Equal(["steps"], Schema.GetProperty("required").EnumerateArray().Select(static name => name.GetString()));
        Assert.Equal(["call", "from", "value", "steps", "choose"], Keys(Schema.GetProperty("$defs").GetProperty("Step")));
    }

    [Fact]
    public void Schema_ConditionUnionIsTheOperatorSetInOnePlace()
    {
        var keys = Keys(Schema.GetProperty("$defs").GetProperty("Condition"));

        Assert.Equal(["all", "any", "not", "upstream", .. ToolGraphOperators.Comparison], keys);
        Assert.Equal(ToolGraphOperators.Comparison.Length + 4, keys.Length);
        var upstream = Schema.GetProperty("$defs").GetProperty("Condition").GetProperty("oneOf")[3].GetProperty("properties").GetProperty("upstream");
        Assert.Equal(["oneSuccess", "allDone", "allDoneOneSuccess"], upstream.GetProperty("enum").EnumerateArray().Select(static value => value.GetString()));
    }

    [Fact]
    public void Schema_StepKindsCarryTheirCompanionFields()
    {
        var steps = Schema.GetProperty("$defs").GetProperty("Step").GetProperty("oneOf").EnumerateArray()
            .ToDictionary(static branch => branch.GetProperty("required")[0].GetString()!, static branch => branch.GetProperty("properties").EnumerateObject().Select(static p => p.Name).Order().ToArray());

        Assert.Equal(["after", "args", "as", "call", "each", "id", "maxConcurrency", "onError", "repeat", "show", "timeout", "when"], steps["call"]);
        Assert.Equal(["after", "as", "each", "id", "maxConcurrency", "onError", "parallel", "repeat", "show", "steps", "timeout", "when"], steps["steps"]);
        Assert.Equal(["after", "choose", "id", "show", "when"], steps["choose"]);
        Assert.Equal(["after", "id", "show", "value", "when"], steps["value"]);
        Assert.Equal(["after", "avg", "count", "distinct", "filter", "flatten", "from", "group", "id", "max", "min", "pick", "show", "skip", "sort", "sum", "take", "when"], steps["from"]);
    }

    [Theory]
    [InlineData(Example)]
    [InlineData("""{"steps":[{"id":"a","call":"SearchIssues","args":{"query":"x"},"each":"${list}","as":"q","maxConcurrency":2,"timeout":"30s","onError":"continue"}],"maxConcurrency":2,"timeout":"90s"}""")]
    [InlineData("""{"steps":[{"call":"Ping","repeat":{"until":{"equals":["${self.state}","done"]},"max":5,"delay":"2s"}}]}""")]
    [InlineData("""{"steps":[{"call":"Ping","onError":{"fallback":[{"call":"Other"},{"id":"v","value":{"add":["${a.total}",1]}}]}}]}""")]
    [InlineData("""{"steps":[{"steps":[{"call":"A"},{"call":"B"}],"parallel":true,"id":"g","after":["x"],"show":true}]}""")]
    [InlineData("""{"steps":[{"id":"due","value":{"dateAdd":["${ticket.created}","P7D"]}}]}""")]
    [InlineData("""{"steps":[{"from":["${a.items}","${b.items}"],"filter":{"contains":["${item.labels}","bug"]},"distinct":true,"sort":["-updated","id"],"skip":1,"take":5,"pick":["id","title"],"flatten":"f","group":"owner"}]}""")]
    [InlineData("""{"steps":[{"from":"${a}","pick":"id"},{"from":"${a}","pick":{"label":"name","total":{"mul":["${item.price}","${item.qty}"]}}},{"from":"${a}","sum":{"mul":["${item.price}","${item.qty}"]}},{"from":"${a}","count":true}]}""")]
    [InlineData("""{"steps":[{"call":"Ping","when":{"all":[{"upstream":"oneSuccess"},{"not":{"isNull":["${a.b}"]}},{"any":[{"matches":["${t}","^fix",{"options":"ignoreCase"}]},{"between":["${n}",1,5]}]}]}}]}""")]
    public void Binder_AcceptsTheDsl(string plan)
    {
        using var document = JsonDocument.Parse(plan);
        var result = ToolGraphPlan.AIContract.Bind(document.RootElement);

        Assert.Empty(result.Errors);
        Assert.IsType<ToolGraphPlan>(result.Value);
    }

    [Fact]
    public void Binder_ReadsTheExampleIntoTypedSteps()
    {
        using var document = JsonDocument.Parse(Example);
        var plan = (ToolGraphPlan)ToolGraphPlan.AIContract.Bind(document.RootElement).Value!;

        Assert.Collection(plan.Steps,
            step => Assert.Equal("SearchIssues", Assert.IsType<ToolStep>(step).Call),
            step => Assert.Equal("status", Assert.IsType<ToolStep>(step).Show!.Value[0].GetString()),
            step => Assert.Equal(5, Assert.IsType<DataStep>(step).Take),
            step => Assert.Equal(2, Assert.IsType<ChooseStep>(step).Choose.Count),
            step => Assert.Equal("issue", Assert.IsType<ToolStep>(step).As));
        Assert.IsType<EqualsCondition>(((ChooseStep)plan.Steps[3]).Choose[0].When);
    }

    [Theory]
    [InlineData("""{"steps":[{"call":"A","tool":"B"}]}""", "unknown_property", "steps[0].tool")]
    [InlineData("""{"steps":[{"id":"a"}]}""", "missing_union_key", "steps[0]")]
    [InlineData("""{"steps":[{"call":"A","from":"${x}"}]}""", "ambiguous_union_key", "steps[0]")]
    [InlineData("""{"steps":[{"call":"A","when":{"build.status":"x"}}]}""", "missing_union_key", "steps[0].when")]
    [InlineData("""{"steps":[{"call":"A","when":{"upstream":"sometimes"}}]}""", "invalid_enum_value", "steps[0].when.upstream")]
    [InlineData("""{"steps":[{"call":"A","repeat":{"until":{"isTrue":["${a}"]}}}]}""", "missing_required_property", "steps[0].repeat.max")]
    [InlineData("""{"steps":[{"choose":[{"otherwise":true}]}]}""", "missing_required_property", "steps[0].choose[0].steps")]
    [InlineData("""{"steps":[{"steps":[],"each":"${a}","parallel":"yes"}]}""", "invalid_json_kind", "steps[0].parallel")]
    public void Binder_RejectsShapeErrorsWithPaths(string plan, string code, string property)
    {
        using var document = JsonDocument.Parse(plan);
        var error = Assert.Single(ToolGraphPlan.AIContract.Bind(document.RootElement).Errors);

        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(property, error.Property);
    }
}
