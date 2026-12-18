using HPD.Agent.ToolGraph;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>The plans the compiler is checked against: each is compared with its golden file and runs through the invariants.</summary>
internal static class ToolGraphCompilerCases
{
    private const string Open = """{"id":"open","call":"SearchIssues","args":{"query":"login bug","state":"open"}}""";
    private const string Build = """{"id":"build","call":"GetBuildStatus","args":{"buildId":"build-42"},"show":["status"]}""";
    private const string Write = """{"call":"AddComment","args":{"id":"a","text":"t"}}""";

    internal sealed record Case(string Steps, string Tail = "", ToolGraphSettings? Config = null);

    public static IReadOnlyDictionary<string, Case> All { get; } = new SortedDictionary<string, Case>(StringComparer.Ordinal)
    {
        ["single_call"] = new("""{"call":"SearchIssues","args":{"query":"x"}}"""),
        ["parallel_reads"] = new(Open + "," + Build),
        ["read_and_write_unlinked"] = new(Open + "," + Write),
        ["write_reads_a_read"] = new(Open + ""","""
            + """{"id":"top","from":"${open.items}","take":1},{"call":"AddComment","args":{"id":"${top.0.id}","text":"t"}}"""),
        ["two_writes_in_order"] = new(Write + "," + """{"call":"SetLabels","args":{"id":"a","labels":["x"]}},""" + Write),
        ["reads_between_writes"] = new(Write + "," + Open + "," + Build + "," + Write),
        ["after_orders_reads"] = new(Open + ""","""
            + """{"id":"later","call":"GetBuildStatus","args":{"buildId":"b"},"after":["open"]}"""),
        ["each_read_only"] = new(Open + "," + """{"each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"}}"""),
        ["each_read_only_lowered"] = new(Open + "," + """{"each":"${open.items}","maxConcurrency":2,"call":"GetBuildStatus","args":{"buildId":"${item.id}"}}"""),
        ["each_state_changing"] = new(Open + "," + """{"id":"c","each":"${open.items}","as":"issue","call":"AddComment","args":{"id":"${issue.id}","text":"${issue.title}"}}"""),
        ["each_state_changing_opt_in"] = new(Open + "," + """{"each":"${open.items}","as":"issue","maxConcurrency":3,"call":"AddComment","args":{"id":"${issue.id}","text":"t"}}"""),
        ["each_host_cap"] = new(Open + "," + """{"each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"}}""", Config: new ToolGraphSettings { MaxConcurrency = 2 }),
        ["each_results_are_read"] = new(Open + ","
            + """{"id":"many","each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"}},"""
            + """{"id":"ok","from":"${many}","take":2},{"call":"AddComment","args":{"id":"${many.0.url}","text":"t"},"when":{"equals":["${many.0.status}","Succeeded"]}}"""),
        ["repeat_with_delay"] = new("""{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":5,"delay":"5s"},"show":["status"]}"""),
        ["repeat_once"] = new("""{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"equals":["${poll.status}","Succeeded"]},"max":1}}"""),
        ["repeat_group"] = new("""{"id":"g","repeat":{"until":{"equals":["${g.status}","Succeeded"]},"max":3,"delay":"1s"},"steps":[""" + Write + ""","""
            + """{"id":"st","call":"GetBuildStatus","args":{"buildId":"b"}}]}"""),
        ["each_with_repeat"] = new(Open + "," + """{"id":"r","each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"},"repeat":{"until":{"isNotEmpty":["${item.labels}"]},"max":2}}"""),
        ["choose_with_otherwise"] = new(Build + ","
            + """{"choose":[{"when":{"equals":["${build.status}","Succeeded"]},"steps":[{"call":"GetTestResults","args":{"buildId":"b"},"show":["passed","failed"]}]},"""
            + """{"otherwise":true,"steps":[{"call":"GetBuildLogs","args":{"buildId":"b","tail":200},"show":["text"]}]}]}"""),
        ["choose_without_otherwise"] = new(Build + ","
            + """{"id":"pick","choose":[{"when":{"equals":["${build.status}","Succeeded"]},"steps":[""" + Write + ""","""
            + """{"call":"SetLabels","args":{"id":"a","labels":["x"]}}]},{"when":{"equals":["${build.status}","Failed"]},"steps":[]}]},""" + Write),
        ["choose_branch_step_read_later"] = new(Build + ","
            + """{"choose":[{"when":{"equals":["${build.status}","Succeeded"]},"steps":[{"id":"inner","call":"GetTestResults","args":{"buildId":"b"}}]}]},"""
            + """{"call":"AddComment","args":{"id":"a","text":"passed=${inner.passed}"}}"""),
        ["group_nested"] = new(Open + "," + """{"id":"g","steps":[{"id":"a","call":"AddComment","args":{"id":"x","text":"n=${open.total}"}},{"steps":[""" + Write + """,{"call":"SearchIssues","args":{"query":"q"}}]}]},"""
            + """{"call":"SetLabels","args":{"id":"${g.items.0.id}","labels":["x"]}}"""),
        ["group_parallel"] = new("""{"steps":[""" + Write + "," + Write + ""","""
            + """{"call":"SetLabels","args":{"id":"a","labels":["x"]}}],"parallel":true,"maxConcurrency":2},""" + Write),
        ["group_each"] = new(Open + "," + """{"each":"${open.items}","as":"issue","steps":[{"id":"inner","call":"AddComment","args":{"id":"${issue.id}","text":"t"}},"""
            + """{"call":"GetBuildStatus","args":{"buildId":"${issue.id}"}}]}"""),
        ["group_inner_when_reads_outer"] = new(Open + "," + """{"steps":[{"when":{"gt":["${open.total}",1]},"call":"AddComment","args":{"id":"a","text":"t"}}]}"""),
        ["group_each_reads_outer"] = new(Open + "," + """{"steps":[{"each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"}}]}"""),
        ["upstream_alone"] = new("""{"id":"a","call":"GetBuildStatus","args":{"buildId":"a"}},{"id":"b","call":"GetBuildStatus","args":{"buildId":"b"}},"""
            + """{"id":"c","call":"SearchIssues","args":{"query":"q"},"after":["a","b"],"when":{"upstream":"oneSuccess"}},{"id":"d","call":"SearchIssues","args":{"query":"d"},"after":["a"]}"""),
        ["upstream_in_all"] = new("""{"id":"a","call":"GetBuildStatus","args":{"buildId":"a"}},{"id":"b","call":"GetBuildStatus","args":{"buildId":"b"}},"""
            + """{"call":"SearchIssues","args":{"query":"q"},"after":["a","b"],"when":{"all":[{"upstream":"allDoneOneSuccess"},{"equals":["${a.status}","Failed"]}]}}"""),
        ["when_reads_two_steps"] = new(Open + "," + Build + "," + """{"call":"AddComment","args":{"id":"a","text":"t"},"when":{"all":[{"gt":[{"add":["${open.total}",1]},3]},{"equals":["${build.status}","Succeeded"]}]}}"""),
        ["on_error_modes"] = new("""{"id":"s","call":"AddComment","args":{"id":"a","text":"t"}},"""
            + """{"id":"stop","call":"AddComment","args":{"id":"a","text":"t"},"onError":"stop"},"""
            + """{"id":"cont","call":"AddComment","args":{"id":"a","text":"t"},"onError":"continue"},"""
            + """{"id":"skip","call":"AddComment","args":{"id":"a","text":"t"},"onError":"skipDependents"},"""
            + """{"id":"after","call":"SearchIssues","args":{"query":"${cont.id}"}}"""),
        ["on_error_fallback"] = new("""{"id":"main","call":"AddComment","args":{"id":"a","text":"t"},"onError":{"fallback":[{"id":"f1","call":"SearchIssues","args":{"query":"q"}},"""
            + """{"call":"SetLabels","args":{"id":"${f1.items.0.id}","labels":["x"]}}]}},{"call":"AddComment","args":{"id":"${main.id}","text":"t"}}"""),
        ["on_error_fallback_each"] = new(Open + "," + """{"each":"${open.items}","as":"issue","call":"AddComment","args":{"id":"${issue.id}","text":"t"},"onError":{"fallback":[{"call":"NotifyTeam","args":{"message":"${issue.id}"}}]}}"""),
        ["on_error_stop_each"] = new(Open + "," + """{"each":"${open.items}","call":"AddComment","args":{"id":"${item.id}","text":"t"},"onError":"stop"}"""),
        ["data_step"] = new(Open + "," + """{"id":"top","from":"${open.items}","filter":{"contains":["${item.labels}","bug"]},"sort":"-title","take":5,"pick":["id","title"],"show":true}"""),
        ["data_aggregate"] = new(Open + "," + """{"id":"n","from":["${open.items}","${open.items}"],"count":true},{"id":"g","from":"${open.items}","group":"id"}"""),
        ["value_step"] = new(Open + "," + """{"id":"due","value":{"add":["${open.total}",1]},"show":true},{"call":"AddComment","args":{"id":"a","text":"${due}"}}"""),
        ["show_selections"] = new(Open.Replace("}}", "},\"show\":[\"total\",\"items.0.id\"]}", StringComparison.Ordinal) + "," + Build
            + "," + """{"id":"w","call":"AddComment","args":{"id":"a","text":"t"},"show":true}"""),
        ["timeouts_and_caps"] = new(Open.Replace("}}", "},\"timeout\":\"30s\"}", StringComparison.Ordinal) + "," + Build, Tail: ",\"maxConcurrency\":2,\"timeout\":\"90s\""),
        ["example_048_4_6"] = new("""{"id":"open","call":"SearchIssues","args":{"query":"login bug","state":"open"}},"""
            + """{"id":"build","call":"GetBuildStatus","args":{"buildId":"build-42"},"show":["status"]},"""
            + """{"id":"top","from":"${open.items}","sort":"-title","take":5,"pick":["id","title"]},"""
            + """{"choose":[{"when":{"equals":["${build.status}","Succeeded"]},"steps":[{"call":"GetTestResults","args":{"buildId":"build-42"},"show":["passed","failed"]}]},"""
            + """{"otherwise":true,"steps":[{"call":"GetBuildLogs","args":{"buildId":"build-42","tail":200},"show":["text"]}]}]},"""
            + """{"each":"${top}","as":"issue","maxConcurrency":3,"call":"AddComment","args":{"id":"${issue.id}","text":"${issue.title}: linked to build-42"}}"""),
        ["unnamed_steps_in_nested_positions"] = new("""{"call":"SearchIssues","args":{"query":"a"}},{"steps":[{"call":"SearchIssues","args":{"query":"b"}},"""
            + """{"choose":[{"when":{"isTrue":[true]},"steps":[{"call":"SearchIssues","args":{"query":"c"}},{"steps":[{"call":"SearchIssues","args":{"query":"d"}}]}]}]}]},"""
            + """{"choose":[{"otherwise":true,"steps":[{"call":"AddComment","args":{"id":"a","text":"t"},"onError":{"fallback":[{"call":"SearchIssues","args":{"query":"e"}}]}}]}]}"""),
        ["repeat_until_reads_outer"] = new(Open + "," + """{"id":"poll","call":"GetBuildStatus","args":{"buildId":"b"},"repeat":{"until":{"all":[{"equals":["${poll.status}","Succeeded"]},{"gt":["${open.total}",0]}]},"max":3}}"""),
        ["branch_reads_inside_group"] = new("""{"id":"g","steps":[{"id":"a","call":"GetBuildStatus","args":{"buildId":"x"}},{"id":"b","call":"SearchIssues","args":{"query":"q"}}]},"""
            + """{"choose":[{"when":{"all":[{"equals":["${a.status}","Succeeded"]},{"gt":["${g.total}",0]}]},"steps":[""" + Write + """]}]}"""),
        ["when_reads_inside_group_and_group"] = new("""{"id":"g","steps":[{"id":"a","call":"GetBuildStatus","args":{"buildId":"x"}},{"id":"b","call":"SearchIssues","args":{"query":"q"}}]},"""
            + """{"call":"AddComment","args":{"id":"a","text":"t"},"when":{"equals":["${a.status}","Succeeded"]}}"""),
        ["nested_group_export"] = new("""{"id":"g","steps":[{"id":"inner","steps":[{"id":"x","call":"GetBuildStatus","args":{"buildId":"x"}},{"id":"y","call":"SearchIssues","args":{"query":"q"}}]},"""
            + """{"id":"z","call":"SearchIssues","args":{"query":"z"}}]},{"call":"AddComment","args":{"id":"a","text":"t"},"when":{"all":[{"equals":["${x.status}","Succeeded"]},{"gt":["${z.total}",0]}]}}"""),
        ["group_reads_sibling_group"] = new("""{"id":"g1","steps":[{"id":"a","call":"GetBuildStatus","args":{"buildId":"x"}},{"id":"b","call":"SearchIssues","args":{"query":"q"}}]},"""
            + """{"id":"g2","steps":[{"call":"AddComment","args":{"id":"a","text":"t"},"when":{"equals":["${a.status}","Succeeded"]}}]}"""),
        ["group_each_inner_reads_item"] = new(Open + "," + """{"each":"${open.items}","steps":[{"when":{"isNotEmpty":["${item.labels}"]},"call":"AddComment","args":{"id":"${item.id}","text":"t"}}]}"""),
        ["branch_inner_when_reads_outer_in_group"] = new(Build + "," + """{"steps":[{"choose":[{"when":{"equals":["${build.status}","Succeeded"]},"steps":[""" + Write + """]}]}]}"""),
        ["idempotent_replay"] = new("""{"call":"NotifyTeam","args":{"message":"m"}},{"call":"GetBuildStatusSafe","args":{"buildId":"b"}},{"call":"AddComment","args":{"id":"a","text":"t"}}"""),
    };

    public static TheoryData<string> Names => [.. All.Keys];
}
