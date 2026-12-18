using System.Text.Json;
using HPD.Agent.ToolGraph;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>The plan checker over real generated tools with declared result shapes.</summary>
public sealed class ToolGraphPlanCheckerTests
{
    private const string Open = """{"id":"open","call":"SearchIssues","args":{"query":"x"}}""";
    private const string Build = """{"id":"build","call":"GetBuildStatus","args":{"buildId":"b"}}""";
    private const string Raw = """{"id":"raw","call":"Raw"}""";
    private const string Top = """{"id":"top","from":"${open.items}","take":5}""";

    private static IReadOnlyList<ToolGraphPlanError> Check(string steps, ToolGraphSettings? config = null, string tail = "", params string[] excluded)
    {
        steps = steps.Replace("@open", Open).Replace("@build", Build).Replace("@raw", Raw).Replace("@top", Top);
        using var document = JsonDocument.Parse("{\"steps\":[" + steps + "]" + tail + "}");
        var names = new HashSet<string>(ToolGraphPlanChecker.DefaultExcluded, StringComparer.Ordinal);
        names.UnionWith(excluded);
        return ToolGraphPlanChecker.Check(document.RootElement.Clone(), ToolGraphTestCatalog.Instance, config ?? new ToolGraphSettings(), names);
    }

    [Fact]
    public void TheExamplePlan_HasNoErrors()
    {
        using var document = JsonDocument.Parse(ToolGraphPlanSchemaTests.Example);

        Assert.Empty(ToolGraphPlanChecker.Check(document.RootElement.Clone(), ToolGraphTestCatalog.Instance, new ToolGraphSettings(), ToolGraphPlanChecker.DefaultExcluded));
    }

    [Theory]
    // each, as, repeat, groups, data-step item paths, value steps
    [InlineData("""@open,{"each":"${open.items}","as":"q","call":"AddComment","args":{"id":"${q.id}","text":"${q.title} (${q.labels.0})"}}""")]
    [InlineData("""@open,{"each":"${open.items}","call":"AddComment","args":{"id":"${item.id}","text":"t"}}""")]
    [InlineData("""{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":3,"delay":"2s"}}""")]
    [InlineData("""{"id":"g","steps":[@open,@build]},{"call":"GetBuildLogs","args":{"buildId":"${g.url}"}}""")]
    [InlineData("""@open,{"id":"many","each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"}},{"call":"AddComment","args":{"id":"${many.0.status}","text":"${many[1].url}"}}""")]
    [InlineData("""@open,{"from":"${open.items}","filter":{"contains":["${item.labels}","bug"]},"sort":["-title","id"],"pick":{"id":"id","y":{"mul":[{"length":["${item.title}"]},2]}},"distinct":"title","group":"id"}""")]
    [InlineData("""@open,@top,{"id":"ids","from":"${open.items}","pick":"id"},{"id":"more","from":["${top}","${ids}"],"pick":["whatever"]},{"id":"due","value":{"add":["${open.total}",1]}},{"call":"GetBuildLogs","args":{"buildId":"b","tail":"${due}"}},{"call":"CloseAll","args":{"ids":"${more}"}}""")]
    [InlineData("""@open,@raw,{"call":"AddComment","args":{"id":"${raw}","text":"t"}},{"id":"s","from":"${open.items}","show":true},{"id":"x","value":1,"show":true}""")]
    [InlineData("""@open,{"choose":[{"when":{"all":[{"upstream":"oneSuccess"},{"exists":["${open.total}"]}]},"steps":[{"call":"AddComment","args":{"id":"a","text":"b"}}]},{"otherwise":true,"steps":[]}]}""")]
    [InlineData("""{"id":"a","call":"AddComment","args":{"id":"x","text":"$${literal} ${b.id}"},"after":["b"]},{"id":"b","call":"AddComment","args":{"id":"x","text":"t"}}""")]
    [InlineData("""{"call":"AddComment","args":{"id":"x","text":"t"},"onError":{"fallback":[{"call":"AddComment","args":{"id":"y","text":"t"}}]}}""")]
    // operator names are not reserved
    [InlineData("""{"id":"all","value":1},{"id":"count","value":2},{"id":"equals","value":3},{"call":"GetBuildLogs","args":{"buildId":"${count} ${equals}","tail":"${all}"}}""")]
    [InlineData("""@open,{"each":"${open.items}","as":"not","call":"AddComment","args":{"id":"${not.id}","text":"t"}}""")]
    [InlineData("""@open,{"each":"${open.items}","as":"item","call":"AddComment","args":{"id":"${item.id}","text":"t"}}""")]
    // derived shapes of data and value steps: paths into them are checked, and ids inside a branch are readable by their own ids
    [InlineData("""@open,@top,{"call":"AddComment","args":{"id":"${top.0.id}","text":"t"}}""")]
    [InlineData("""{"id":"v","value":{"add":[1,2]}},{"call":"GetBuildLogs","args":{"buildId":"x","tail":"${v}"}}""")]
    [InlineData("""@open,{"choose":[{"when":{"isTrue":[true]},"steps":[{"id":"inner","call":"AddComment","args":{"id":"a","text":"b"}}]}]},{"call":"AddComment","args":{"id":"${inner.id}","text":"t"}}""")]
    public void ValidPlans_HaveNoErrors(string steps) => Assert.Empty(Check(steps));

    [Theory]
    // shape errors come from the generated binder
    [InlineData("""{"id":"a"}""", "invalid_plan", "steps[0]")]
    [InlineData("""{"call":"AddComment","onError":{"fallback":[{"id":"x"}]}}""", "invalid_plan", "steps[0].onError.fallback[0]")]
    [InlineData("""{"call":"AddComment","onError":"retry"}""", "invalid_plan", "steps[0].onError")]
    // tools
    [InlineData("""{"call":"Nope"}""", "unknown_tool", "steps[0].call")]
    [InlineData("""{"call":"execute_tool_graph","args":{"steps":"x"}}""", "excluded_tool", "steps[0].call")]
    [InlineData("""{"steps":[{"call":"Parent","args":{"message":"m"}}]}""", "excluded_tool", "steps[0].steps[0].call")]
    [InlineData("""{"choose":[{"when":{"isTrue":[true]},"steps":[]},{"otherwise":true,"steps":[{"call":"Parent","args":{"message":"m"}}]}]}""", "excluded_tool", "steps[0].choose[1].steps[0].call")]
    [InlineData("""{"call":"AddComment","args":{"id":"a","text":"b"},"onError":{"fallback":[{"call":"execute_tool_graph"}]}}""", "excluded_tool", "steps[0].onError.fallback[0].call")]
    [InlineData("""{"call":"Secret","args":{"message":"m"}}""", "excluded_tool", "steps[0].call")]
    [InlineData("""{"steps":[{"call":"Nope"}]}""", "unknown_tool", "steps[0].steps[0].call")]
    // ids and names
    [InlineData("""{"id":"a","call":"Raw"},{"id":"a","call":"Raw"}""", "invalid_plan", "steps[1].id")]
    [InlineData("""{"id":"item","call":"Raw"}""", "invalid_plan", "steps[0].id")]
    [InlineData("""{"id":"upstream","call":"Raw"}""", "invalid_plan", "steps[0].id")]
    [InlineData("""{"id":"count","value":1},{"id":"value","value":1}""", "invalid_plan", "steps[1].id")]
    [InlineData("""{"id":"literal","call":"Raw"}""", "invalid_plan", "steps[0].id")]
    [InlineData("""{"id":"value","call":"Raw"}""", "invalid_plan", "steps[0].id")]
    [InlineData("""{"id":"a-b","call":"Raw"}""", "invalid_plan", "steps[0].id")]
    [InlineData("""@open,{"each":"${open.items}","as":"upstream","call":"Raw"}""", "invalid_plan", "steps[1].as")]
    [InlineData("""@open,{"each":"${open.items}","as":"literal","call":"Raw"}""", "invalid_plan", "steps[1].as")]
    [InlineData("""@open,{"each":"${open.items}","as":"open","call":"Raw"}""", "invalid_plan", "steps[1].as")]
    [InlineData("""{"as":"x","call":"Raw"}""", "invalid_plan", "steps[0].as")]
    // references and paths
    [InlineData("""{"call":"AddComment","args":{"id":"${nope.x}","text":"t"}}""", "unknown_step", "steps[0].args.id")]
    [InlineData("""{"call":"Raw","after":["nope"]}""", "unknown_step", "steps[0].after")]
    [InlineData("""@open,{"call":"Raw","each":"${nope}"}""", "unknown_step", "steps[1].each")]
    [InlineData("""{"call":"AddComment","args":{"id":"${item.id}","text":"t"}}""", "unknown_step", "steps[0].args.id")]
    [InlineData("""@open,{"call":"AddComment","when":{"equals":["${open.total}",1]},"args":{"id":"${q.id}","text":"t"},"each":"${open.items}","as":"q"},{"call":"Raw","when":{"exists":["${q.id}"]}}""", "unknown_step", "steps[2].when.exists[0]")]
    [InlineData("""@open,{"from":"${open.items}","filter":{"equals":["${other.x}",1]}}""", "unknown_step", "steps[1].filter.equals[0]")]
    [InlineData("""@open,{"call":"AddComment","args":{"id":"${open.nothing}","text":"t"}}""", "invalid_path", "steps[1].args.id")]
    [InlineData("""@open,{"call":"AddComment","args":{"id":"${open.items.0.idd}","text":"t"}}""", "invalid_path", "steps[1].args.id")]
    [InlineData("""@open,{"call":"AddComment","args":{"id":"${open.total.x}","text":"t"}}""", "invalid_path", "steps[1].args.id")]
    [InlineData("""{"id":"v","value":1},{"call":"Raw","when":{"exists":["${v.x}"]}}""", "invalid_path", "steps[1].when.exists[0]")]
    [InlineData("""@open,@top,{"call":"AddComment","args":{"id":"${top.0.nope}","text":"t"}}""", "invalid_path", "steps[2].args.id")]
    [InlineData("""{"id":"b","call":"GetBuildStatus","args":{"buildId":"b"},"show":["status","nothing"]}""", "invalid_path", "steps[0].show[1]")]
    [InlineData("""{"id":"b","call":"GetBuildStatus","args":{"buildId":"b"},"show":"status"}""", "invalid_plan", "steps[0].show")]
    [InlineData("""@open,{"each":"${open.items}","as":"q","call":"AddComment","args":{"id":"${q.nope}","text":"t"}}""", "invalid_path", "steps[1].args.id")]
    [InlineData("""@open,{"id":"many","each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"x"}},{"call":"Raw","when":{"exists":["${many.status}"]}}""", "invalid_path", "steps[2].when.exists[0]")]
    [InlineData("""{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.zzz}",1]},"max":2}}""", "invalid_path", "steps[0].repeat.until.equals[0]")]
    [InlineData("""@open,{"from":"${open.items}","pick":["id","nope"]}""", "invalid_path", "steps[1].pick[1]")]
    [InlineData("""@open,{"from":"${open.items}","filter":{"equals":["${item.nope}",1]}}""", "invalid_path", "steps[1].filter.equals[0]")]
    [InlineData("""@open,{"from":"${open.items}","sort":"-nope"}""", "invalid_path", "steps[1].sort")]
    // unknown shapes: whole values only
    [InlineData("""@raw,{"call":"AddComment","args":{"id":"${raw.x}","text":"t"}}""", "unknown_shape", "steps[1].args.id")]
    [InlineData("""@raw,{"call":"AddComment","args":{"id":"a","text":"${raw.0}"}}""", "unknown_shape", "steps[1].args.text")]
    [InlineData("""@raw,{"from":"${raw}","take":1}""", "unknown_shape", "steps[1].from")]
    [InlineData("""@raw,{"id":"b","call":"Raw","show":["x"]}""", "unknown_shape", "steps[1].show[0]")]
    [InlineData("""{"id":"c","choose":[{"otherwise":true,"steps":[]}]},{"call":"Raw","when":{"exists":["${c.x}"]}}""", "unknown_shape", "steps[1].when.exists[0]")]
    // types
    [InlineData("""@open,{"call":"AddComment","args":{"id":"a","text":"x ${open.items}"}}""", "type_mismatch", "steps[1].args.text")]
    [InlineData("""@build,{"each":"${build.status}","call":"Raw"}""", "type_mismatch", "steps[1].each")]
    [InlineData("""@build,{"from":"${build.status}"}""", "type_mismatch", "steps[1].from")]
    [InlineData("""{"call":"SetLabels","args":{"id":"a","labels":"x"}}""", "type_mismatch", "steps[0].args.labels")]
    [InlineData("""{"call":"SetLabels","args":{"id":"a","labels":["x"],"priority":"high"}}""", "type_mismatch", "steps[0].args.priority")]
    [InlineData("""{"call":"SetLabels","args":{"id":"a","labels":[1]}}""", "type_mismatch", "steps[0].args.labels[0]")]
    [InlineData("""{"call":"AddComment","args":{"id":"a"}}""", "invalid_plan", "steps[0].args.text")]
    [InlineData("""{"call":"AddComment","args":{"id":"a","text":"t","extra":1}}""", "invalid_plan", "steps[0].args.extra")]
    [InlineData("""{"call":"AddComment","args":[1]}""", "type_mismatch", "steps[0].args")]
    [InlineData("""{"call":"AddComment"}""", "invalid_plan", "steps[0].args.id")]
    // malformed references
    [InlineData("""{"call":"AddComment","args":{"id":"a","text":"${open.items"}}""", "invalid_reference", "steps[0].args.text")]
    [InlineData("""{"call":"AddComment","args":{"id":"${}","text":"t"}}""", "invalid_reference", "steps[0].args.id")]
    [InlineData("""{"call":"Raw","when":{"equals":["${a..b}",1]}}""", "invalid_path", "steps[0].when.equals[0]")]
    // data steps, conditions, branches
    [InlineData("""@open,{"from":"open.items"}""", "invalid_plan", "steps[1].from")]
    [InlineData("""@open,{"from":"${open.items}","count":true,"sum":"id"}""", "invalid_plan", "steps[1].sum")]
    [InlineData("""@open,{"from":"${open.items}","take":-1}""", "invalid_plan", "steps[1].take")]
    [InlineData("""{"call":"Raw","when":{"any":[{"upstream":"allDone"}]}}""", "invalid_plan", "steps[0].when.any[0].upstream")]
    [InlineData("""{"call":"Raw","repeat":{"until":{"upstream":"allDone"},"max":2}}""", "invalid_plan", "steps[0].repeat.until.upstream")]
    [InlineData("""{"call":"Raw","repeat":{"until":{"isTrue":[true]},"max":0}}""", "invalid_plan", "steps[0].repeat.max")]
    [InlineData("""{"choose":[{"when":{"isTrue":[true]},"otherwise":true,"steps":[]}]}""", "invalid_plan", "steps[0].choose[0]")]
    [InlineData("""{"choose":[{"steps":[]}]}""", "invalid_plan", "steps[0].choose[0]")]
    [InlineData("""{"choose":[{"otherwise":true,"steps":[]},{"otherwise":true,"steps":[]}]}""", "invalid_plan", "steps[0].choose[1].otherwise")]
    // cycles
    [InlineData("""{"id":"a","call":"AddComment","args":{"id":"${b.id}","text":"t"}},{"id":"b","call":"AddComment","args":{"id":"${a.id}","text":"t"}}""", "dependency_cycle", "steps[0]")]
    [InlineData("""{"id":"a","call":"AddComment","args":{"id":"${a.id}","text":"t"}}""", "dependency_cycle", "steps[0]")]
    [InlineData("""{"id":"a","call":"Raw","after":["b"]},{"id":"b","call":"Raw","after":["c"]},{"id":"c","call":"Raw","after":["a"]}""", "dependency_cycle", "steps[0]")]
    [InlineData("""{"id":"a","call":"Raw","each":"${b}"},{"id":"b","call":"Raw","after":["a"]}""", "dependency_cycle", "steps[0]")]
    [InlineData("""{"id":"g","steps":[{"call":"AddComment","args":{"id":"${g}","text":"t"}}]}""", "dependency_cycle", "steps[0]")]
    // limits
    [InlineData("""{"call":"Raw"},{"call":"Raw"},{"call":"Raw"}""", "limit_exceeded", "steps")]
    [InlineData("""{"call":"Raw","timeout":"2h"}""", "limit_exceeded", "steps[0].timeout")]
    [InlineData("""{"call":"Raw","maxConcurrency":9}""", "limit_exceeded", "steps[0].maxConcurrency")]
    [InlineData("""{"call":"Raw","timeout":"soon"}""", "invalid_plan", "steps[0].timeout")]
    [InlineData("""{"call":"Raw","repeat":{"until":{"isTrue":[true]},"max":2,"delay":"later"}}""", "invalid_plan", "steps[0].repeat.delay")]
    public void Matrix_ReportsTheCodeAtThePath(string steps, string code, string path)
    {
        var errors = Check(steps, new ToolGraphSettings { MaxSteps = 2 }, null, "Secret");

        var error = Assert.Single(errors, e => e.Code == code && e.Path == path);
        Assert.NotEmpty(error.Message);
        Assert.Null(error.Corrected);
    }

    [Theory]
    [InlineData(",\"maxConcurrency\":9", "limit_exceeded", "maxConcurrency")]
    [InlineData(",\"timeout\":\"2h\"", "limit_exceeded", "timeout")]
    [InlineData(",\"timeout\":\"-1s\"", "invalid_plan", "timeout")]
    [InlineData(",\"maxConcurrency\":0", "invalid_plan", "maxConcurrency")]
    public void RootCeilings_AreCheckedAgainstTheConfig(string tail, string code, string path)
    {
        var error = Assert.Single(Check("""{"call":"Raw"}""", null, tail));

        Assert.Equal((code, path), (error.Code, error.Path));
    }

    [Fact]
    public void LimitsFollowTheConfig()
    {
        var config = new ToolGraphSettings { MaxSteps = 5, MaxConcurrency = 8, Timeout = TimeSpan.FromMinutes(10) };

        Assert.Empty(Check("""{"call":"Raw","timeout":"10m","maxConcurrency":8},{"steps":[{"call":"Raw"},{"call":"Raw"}]},{"call":"Raw"}""", config, ",\"timeout\":\"600s\",\"maxConcurrency\":8"));
        Assert.Contains(Check("""{"call":"Raw"},{"steps":[{"call":"Raw"},{"call":"Raw"}]},{"call":"Raw"}""", config with { MaxSteps = 4 }), e => e.Code == "limit_exceeded" && e.Path == "steps");
    }

    [Fact]
    public void Cycle_NamesTheStepsInOrder()
    {
        var error = Assert.Single(Check("""{"id":"a","call":"Raw","after":["b"]},{"id":"b","call":"Raw","after":["a"]}"""));

        Assert.Equal("dependency_cycle", error.Code);
        Assert.Contains("a -> b -> a", error.Message);
    }

    [Fact]
    public void SeveralErrors_AreCollectedInOnePass()
    {
        var errors = Check("""
            {"id":"a","call":"Nope"},
            {"id":"a","call":"execute_tool_graph"},
            @open,
            {"call":"AddComment","args":{"id":"${ghost.id}","text":"${open.nothing}"}},
            {"call":"SetLabels","args":{"id":"x","labels":"y"}}
            """);

        Assert.Equal(
            [("unknown_tool", "steps[0].call"), ("invalid_plan", "steps[1].id"), ("unknown_step", "steps[3].args.id"),
             ("invalid_path", "steps[3].args.text"), ("type_mismatch", "steps[4].args.labels"), ("excluded_tool", "steps[1].call")],
            errors.Select(static e => (e.Code, e.Path)).ToArray());
    }

    [Fact]
    public void Checking_IsPureAndLeavesToolMetadataAlone()
    {
        var search = ToolGraphTestCatalog.Instance.Find("SearchIssues")!;
        var comment = ToolGraphTestCatalog.Instance.Find("AddComment")!;
        var plan = """@open,{"call":"AddComment","args":{"id":"${open.nothing}","text":"t"}}""";

        var first = Check(plan);
        var second = Check(plan);

        Assert.Equal(first.Select(static e => (e.Code, e.Path, e.Message)), second.Select(static e => (e.Code, e.Path, e.Message)));
        Assert.True(FunctionReadOnly.Resolve(search));
        Assert.False(FunctionReadOnly.Resolve(comment));
        Assert.Same(search, ToolGraphTestCatalog.Instance.Find("SearchIssues"));
    }

    [Fact]
    public void UnknownStep_ListsTheAvailableIds()
    {
        var error = Assert.Single(Check("""@open,{"call":"AddComment","args":{"id":"${opn.items}","text":"t"}}"""));

        Assert.Equal("unknown_step", error.Code);
        Assert.Equal("Available ids: open.", error.Hint);
    }

    [Fact]
    public void InvalidPath_ListsTheFieldsAtThatPoint()
    {
        var error = Assert.Single(Check("""@open,{"call":"AddComment","args":{"id":"${open.itms}","text":"t"}}"""));

        Assert.Contains("'items', 'total'", error.Message);
    }

    [Fact]
    public void UnknownShapeHint_TellsTheModelToShowThatStep()
    {
        var error = Assert.Single(Check("""@raw,{"call":"AddComment","args":{"id":"${raw.x}","text":"t"}}"""));

        Assert.Contains("Show that step", error.Message);
    }
}
