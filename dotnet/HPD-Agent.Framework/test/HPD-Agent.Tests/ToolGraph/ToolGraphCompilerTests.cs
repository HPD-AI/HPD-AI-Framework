using System.Text.Json;
using HPD.Agent.ToolGraph;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Validation;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>The compiled plan of every case in the matrix, against its golden file and the invariants of 048 section 5.</summary>
public sealed class ToolGraphCompilerTests
{
    private static ToolGraphCompilation CompileCase(string name)
    {
        var plan = ToolGraphCompilerCases.All[name];
        return ToolGraphCompilerHarness.Compile(plan.Steps, plan.Tail, plan.Config);
    }

    /// <summary>Every graph of a compilation: the plan's and each nested one (groups, map processors, loops, fallbacks).</summary>
    private static IEnumerable<GraphConfig> Graphs(GraphConfig graph)
    {
        yield return graph;
        foreach (var node in graph.Nodes.Values)
        {
            foreach (var nested in new[] { node.SubGraph, node.MapProcessorGraph })
                if (nested is not null)
                    foreach (var inner in Graphs(nested))
                        yield return inner;
        }
    }

    private static IEnumerable<NodeConfig> Nodes(GraphConfig graph) => Graphs(graph).SelectMany(static g => g.Nodes.Values);

    [Theory]
    [MemberData(nameof(Names))]
    public void TheCompiledPlan_MatchesItsGoldenFile(string name) =>
        ToolGraphCompilerHarness.AssertGolden(name, CompileCase(name));

    public static TheoryData<string> Names => ToolGraphCompilerCases.Names;

    [Theory]
    [MemberData(nameof(Names))]
    public void EveryNode_HasAnExplicitErrorPolicy_AndNoRetryOrCache(string name)
    {
        foreach (var node in Nodes(CompileCase(name).Graph))
        {
            // Graph requires a recovery-only node to have no error policy: it runs only when another node's policy asks for it.
            if (node.RecoveryOnly)
                Assert.Null(node.ErrorPolicy);
            else
                Assert.True(node.ErrorPolicy is not null, $"{node.Id} has no error policy");
            Assert.Null(node.RetryPolicy);
            Assert.Null(node.Cache);
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void TheStepMap_RoundTrips(string name)
    {
        var compilation = CompileCase(name);
        var nodes = Nodes(compilation.Graph).Select(static n => n.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in compilation.Steps.Entries)
        {
            Assert.Same(entry, compilation.Steps.ByNodeId(entry.NodeId));
            Assert.Same(entry, compilation.Steps.ByPath(entry.Path));
            if (entry.Id is { } id)
            {
                Assert.Same(entry, compilation.Steps.ById(id));
                Assert.Equal(id, entry.NodeId);
            }
            else
                Assert.Equal(entry.Path, entry.NodeId);
            Assert.Contains(entry.NodeId, nodes);
            Assert.Equal(entry.Id ?? entry.Path, entry.ReportId);
        }
        // A generated id has the form of a path, which a step id never has.
        Assert.All(compilation.Steps.Entries.Where(static e => e.Id is null), static e => Assert.Contains('[', e.NodeId));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void TheGraph_IsAcyclic_ExceptARepeatLoopOnOneNode(string name)
    {
        var compilation = CompileCase(name);
        foreach (var graph in Graphs(compilation.Graph))
        {
            foreach (var edge in graph.Edges.Where(static e => e.From == e.To))
            {
                Assert.NotNull(edge.MaxTraversals);
                Assert.NotNull(edge.When);
            }

            var edges = graph.Edges.Where(static e => e.From != e.To).GroupBy(static e => e.From).ToDictionary(static g => g.Key, static g => g.Select(static e => e.To).ToList());
            var state = new Dictionary<string, int>(StringComparer.Ordinal);
            bool Cycle(string node)
            {
                state[node] = 1;
                foreach (var next in edges.GetValueOrDefault(node) ?? [])
                {
                    if (state.GetValueOrDefault(next) == 1 || state.GetValueOrDefault(next) == 0 && Cycle(next))
                        return true;
                }
                state[node] = 2;
                return false;
            }
            Assert.False(edges.Keys.Any(node => state.GetValueOrDefault(node) == 0 && Cycle(node)), $"{graph.GraphId} has a cycle");
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void TheGraph_PassesGraphsOwnValidation_AndRoundTripsThroughItsDocument(string name)
    {
        var compilation = CompileCase(name);
        var graph = new GraphConfigCompiler().Compile(compilation.Graph);
        var result = GraphValidator.Validate(graph);
        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(static e => $"{e.Code}: {e.Message}")));
        foreach (var node in graph.Nodes.Where(static n => n.MapProcessorGraph is not null || n.SubGraph is not null))
        {
            foreach (var inner in new[] { node.SubGraph, node.MapProcessorGraph }.OfType<HPD.Graph.Abstractions.Graph.Graph>())
            {
                var innerResult = GraphValidator.Validate(inner);
                Assert.True(innerResult.IsValid, string.Join("; ", innerResult.Errors.Select(static e => $"{e.Code}: {e.Message}")));
            }
        }

        var text = GraphConfigSerializer.SerializeConfig(compilation.Graph);
        var read = GraphConfigSerializer.DeserializeConfig(text);
        Assert.NotNull(read);
        Assert.Equal(text, GraphConfigSerializer.SerializeConfig(read!));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Compiling_IsDeterministic(string name) =>
        Assert.Equal(ToolGraphCompilerHarness.Render(CompileCase(name)), ToolGraphCompilerHarness.Render(CompileCase(name)));

    [Fact]
    public void ToolNodes_TakeTheFunctionsReplayPolicy_AndOthersAreNever()
    {
        var compilation = CompileCase("idempotent_replay");
        NodeReplayPolicy Replay(string path) => compilation.Graph.Nodes[compilation.Steps.ByPath(path)!.NodeId].Replay;
        Assert.Equal(NodeReplayPolicy.Idempotent, Replay("steps[0]"));
        Assert.Equal(NodeReplayPolicy.Idempotent, Replay("steps[1]"));
        Assert.Equal(NodeReplayPolicy.Never, Replay("steps[2]"));

        // A unit that holds a tool that may not be replayed may not be replayed either.
        var group = CompileCase("group_nested");
        Assert.Equal(NodeReplayPolicy.Never, group.Graph.Nodes["g"].Replay);
    }

    [Fact]
    public void EveryNode_JoinsByAllSucceeded_ExceptTheEndOfAChoose_AndAStepThatJoinsByUpstream()
    {
        foreach (var name in ToolGraphCompilerCases.All.Keys)
        {
            var graph = CompileCase(name).Graph;
            foreach (var g in Graphs(graph))
            {
                var upstream = g.Edges.Where(static e => e.Upstream is not null).Select(static e => e.To).ToHashSet();
                foreach (var node in g.Nodes.Values.Where(static n => !n.RecoveryOnly))
                {
                    var any = node.HandlerName == ToolGraphKinds.Join || upstream.Contains(node.Id);
                    Assert.True((node.Join == NodeJoin.Any) == any, $"{name}: {node.Id} joins by {node.Join}");
                }
            }
        }
    }

    [Fact]
    public void ImplicitOrder_ChainsStateChangingStepsOnly()
    {
        var edges = CompileCase("reads_between_writes").Graph.Edges.Where(static e => e.From != "$start" && e.To != "$end").Select(static e => (e.From, e.To)).ToList();
        // write, read, read, write: only the two writes are ordered.
        Assert.Equal([("steps[0]", "steps[3]")], edges);

        Assert.Empty(CompileCase("parallel_reads").Graph.Edges.Where(static e => e.From != "$start" && e.To != "$end"));
        Assert.Equal(
            [("steps[0]", "steps[1]"), ("steps[1]", "steps[2]")],
            CompileCase("two_writes_in_order").Graph.Edges.Where(static e => e.From != "$start" && e.To != "$end").Select(static e => (e.From, e.To)));
    }

    [Fact]
    public void AParallelGroup_DoesNotOrderItsOwnSteps_ButIsOrderedAmongItsSiblings()
    {
        var compilation = CompileCase("group_parallel");
        var group = compilation.Graph.Nodes["steps[0]"].SubGraph!;
        Assert.Empty(group.Edges.Where(static e => e.From != "$start" && e.To != "$end"));
        Assert.Equal(2, group.MaxParallelExecutions);
        Assert.Contains(compilation.Graph.Edges, static e => e.From == "steps[0]" && e.To == "steps[1]");
    }

    [Fact]
    public void Each_RunsStateChangingItemsOneAtATime_UnlessOptedIn_AndReadOnlyItemsUpToTheCap()
    {
        MapNode Map(string name, string path) => new(CompileCase(name).Graph.Nodes[path]);
        Assert.Equal(1, Map("each_state_changing", "c").Tasks);
        Assert.Equal(3, Map("each_state_changing_opt_in", "steps[1]").Tasks);
        Assert.Equal(4, Map("each_read_only", "steps[1]").Tasks);
        Assert.Equal(2, Map("each_read_only_lowered", "steps[1]").Tasks);
        Assert.Equal(2, Map("each_host_cap", "steps[1]").Tasks);
        Assert.Equal("$nodes.open.output.items", Map("each_read_only", "steps[1]").Node.MapOver);
    }

    private readonly record struct MapNode(NodeConfig Node)
    {
        public int Tasks => Node.MaxParallelMapTasks!.Value;
    }

    [Fact]
    public void Repeat_IsALoopOnTheStepWithMaxRunsAndDelay()
    {
        var wrapper = CompileCase("repeat_with_delay").Graph.Nodes["poll"];
        Assert.Equal(ToolGraphKinds.Wrap, wrapper.HandlerName);
        var inner = wrapper.SubGraph!;
        Assert.Equal(5, inner.Nodes["poll"].MaxExecutions);
        var loop = Assert.Single(inner.Edges, static e => e.From == e.To);
        Assert.Equal(4, loop.MaxTraversals);
        Assert.Equal(TimeSpan.FromSeconds(5), loop.Delay);
        // The runtime evaluates until and writes its verdict under done; an unchanged output must not end the loop.
        Assert.Equal("""{"not":["${$nodes.poll.done}"]}""", loop.When!.ToString());
        Assert.True(loop.FollowUnchangedOutput);

        // One run needs no loop.
        Assert.DoesNotContain(CompileCase("repeat_once").Graph.Nodes["poll"].SubGraph!.Edges, static e => e.From == e.To);
    }

    [Fact]
    public void Choose_RoutesThroughACaseGroup_WithTheOtherwiseBranchAsDefault()
    {
        var graph = CompileCase("choose_with_otherwise").Graph;
        var routes = graph.Edges.Where(static e => e.From == "steps[1]").ToList();
        Assert.All(routes, static e => Assert.Equal("choose", e.CaseGroup));
        Assert.Equal(0, routes[0].Priority);
        Assert.Equal("""{"equals":["${$nodes.build.output.status}","Succeeded"]}""", routes[0].When!.ToString());
        Assert.True(routes[1].IsDefault);
        Assert.Null(routes[1].When);
        Assert.Equal(["steps[1].choose[0]", "steps[1].choose[1]"], routes.Select(static e => e.To));
        Assert.Equal(NodeKindConfig.Router, graph.Nodes["steps[1]"].Type);
    }

    [Fact]
    public void Upstream_IsOnTheEdge_AndTheRestOfAnAllIsTheCondition()
    {
        var alone = CompileCase("upstream_alone").Graph.Edges.Where(static e => e.To == "c").ToList();
        Assert.All(alone, static e => Assert.Equal(UpstreamRule.OneSuccess, e.Upstream));
        Assert.All(alone, static e => Assert.Null(e.When));

        var inAll = CompileCase("upstream_in_all").Graph.Edges.Where(static e => e.To == "steps[2]" && e.From != "$start").ToList();
        Assert.All(inAll, static e => Assert.Equal(UpstreamRule.AllDoneOneSuccess, e.Upstream));
        Assert.All(inAll, static e => Assert.Equal("""{"equals":["${$nodes.a.output.status}","Failed"]}""", e.When!.ToString()));
    }

    [Fact]
    public void AStepThatJoinsByUpstream_IsNotSkippedByASourceThatFailed()
    {
        var graph = CompileCase("upstream_alone").Graph;
        // a fails: c (upstream) must still run, d (a plain dependent) must be skipped.
        var policy = graph.Nodes["a"].ErrorPolicy!;
        Assert.Equal(PropagationModeConfig.SkipDependents, policy.Mode);
        Assert.Equal(["d"], policy.AffectedNodes);
    }

    [Fact]
    public void OnError_MapsToAnExplicitPolicyPerMode()
    {
        var graph = CompileCase("on_error_modes").Graph;
        Assert.Equal(PropagationModeConfig.SkipDependents, graph.Nodes["s"].ErrorPolicy!.Mode);
        Assert.Equal(PropagationModeConfig.StopGraph, graph.Nodes["stop"].ErrorPolicy!.Mode);
        Assert.Equal(PropagationModeConfig.Isolate, graph.Nodes["cont"].ErrorPolicy!.Mode);
        Assert.Equal(PropagationModeConfig.SkipDependents, graph.Nodes["skip"].ErrorPolicy!.Mode);
    }

    [Fact]
    public void AFallback_IsARecoveryOnlyNodeHoldingTheFallbackSteps()
    {
        var compilation = CompileCase("on_error_fallback");
        var graph = compilation.Graph;
        var primary = graph.Nodes["main"];
        Assert.Equal(PropagationModeConfig.ExecuteFallback, primary.ErrorPolicy!.Mode);
        Assert.Equal(PropagationModeConfig.SkipDependents, primary.ErrorPolicy.ExhaustionMode);
        var recovery = graph.Nodes[primary.ErrorPolicy.FallbackNodeId!];
        Assert.True(recovery.RecoveryOnly);
        Assert.Empty(graph.Edges.Where(e => e.From == recovery.Id || e.To == recovery.Id));
        Assert.Equal(["f1", "steps[0].onError.fallback[1]"], recovery.SubGraph!.Nodes.Keys);
        Assert.Equal(["steps[0].onError.fallback[1]"], recovery.SubGraph.OutputNodes);
        Assert.Equal(ToolGraphStepPlace.Fallback, compilation.Steps.ById("f1")!.Place);
        Assert.Equal("steps[0]", compilation.Steps.ById("f1")!.ParentPath);
    }

    [Fact]
    public void StepsInBranchesAndGroups_KeepTheirPathsAsIds()
    {
        var steps = CompileCase("unnamed_steps_in_nested_positions").Steps;
        Assert.Equal(
            [
                "steps[0]", "steps[1]", "steps[1].steps[0]", "steps[1].steps[1]", "steps[1].steps[1].choose[0].steps[0]",
                "steps[1].steps[1].choose[0].steps[1]", "steps[1].steps[1].choose[0].steps[1].steps[0]", "steps[2]",
                "steps[2].choose[0].steps[0]", "steps[2].choose[0].steps[0].onError.fallback[0]"
            ],
            steps.Entries.Select(static e => e.NodeId));
        Assert.Equal("steps[2].choose[0].steps[0]", steps.ByPath("steps[2].choose[0].steps[0].onError.fallback[0]")!.ParentPath);
        Assert.Equal(0, steps.ByPath("steps[2].choose[0].steps[0]")!.Branch);
        Assert.Equal(1, steps.ByPath("steps[1]")!.Index);
        Assert.Null(steps.ByPath("steps[1].steps[0]")!.Index);
    }

    [Fact]
    public void LimitsAreClamped_AndPlanValuesOnlyLowerThem()
    {
        var graph = CompileCase("timeouts_and_caps").Graph;
        Assert.Equal(TimeSpan.FromSeconds(90), graph.ExecutionTimeout);
        Assert.Equal(2, graph.MaxParallelExecutions);
        Assert.Equal(TimeSpan.FromSeconds(30), graph.Nodes["open"].Timeout);

        // The checker rejects a plan above the host limits; the compiler clamps defensively when it is given one anyway.
        using var document = JsonDocument.Parse("""{"steps":[{"call":"SearchIssues","args":{"query":"q"},"timeout":"9m"}],"maxConcurrency":99,"timeout":"1h"}""");
        var clamped = ToolGraphCompiler.Compile(document.RootElement, ToolGraphCompilerCatalog.Instance, new ToolGraphCompileOptions { Config = new ToolGraphSettings { MaxConcurrency = 3, Timeout = TimeSpan.FromMinutes(5) } });
        Assert.Equal(TimeSpan.FromMinutes(5), clamped.Graph.ExecutionTimeout);
        Assert.Equal(3, clamped.Graph.MaxParallelExecutions);
        Assert.Equal(TimeSpan.FromMinutes(5), clamped.Graph.Nodes["steps[0]"].Timeout);

        var unset = ToolGraphCompilerHarness.Compile("""{"call":"SearchIssues","args":{"query":"q"}}""").Graph;
        Assert.Equal(TimeSpan.FromMinutes(5), unset.ExecutionTimeout);
        Assert.Equal(4, unset.MaxParallelExecutions);

        // No plan timeout: the default is 5 minutes, and the host's ceiling caps the default as it caps a plan's own value.
        Assert.Equal(TimeSpan.FromMinutes(5), ToolGraphCompileOptions.DefaultTimeout);
        var roomy = ToolGraphCompilerHarness.Compile("""{"call":"SearchIssues","args":{"query":"q"}}""", config: new ToolGraphSettings { Timeout = TimeSpan.FromMinutes(30) }).Graph;
        Assert.Equal(TimeSpan.FromMinutes(5), roomy.ExecutionTimeout);
        var tight = ToolGraphCompilerHarness.Compile("""{"call":"SearchIssues","args":{"query":"q"}}""", config: new ToolGraphSettings { Timeout = TimeSpan.FromMinutes(1) }).Graph;
        Assert.Equal(TimeSpan.FromMinutes(1), tight.ExecutionTimeout);
    }

    [Fact]
    public void Show_SelectsOutputNodes_AndKeepsTheSelectionForTheRuntime()
    {
        var compilation = CompileCase("show_selections");
        Assert.Equal(["open", "build", "w"], compilation.Graph.OutputNodes);
        Assert.Equal(["total", "items.0.id"], compilation.Show["open"].Paths);
        Assert.True(compilation.Show["w"].All);
        Assert.Null(CompileCase("single_call").Graph.OutputNodes);
    }

    // Graph prints a quote inside a path as \u0022.
    private static string? Text(HPD.Graph.Abstractions.Expressions.Expression? when) => when?.ToString().Replace("\\u0022", "\\\"", StringComparison.Ordinal);

    [Fact]
    public void ANestedGraph_ReadsOuterStepsFromItsInputs_AndAGroupExportsTheStepsReadFromOutside()
    {
        // A step of a group reads an outer step: the group's input, named {node}.{key}.
        var inner = CompileCase("group_inner_when_reads_outer");
        var group = inner.Graph.Nodes["steps[1]"].SubGraph!;
        Assert.Contains(group.Edges, static e => Text(e.When) == """{"gt":["${$input[\"open.output\"].total}",1]}""");
        Assert.Contains(inner.Graph.Edges, static e => e.From == "open" && e.To == "steps[1]");

        // The loop of a repeat reads another step the same way, in its own graph.
        var loop = Assert.Single(CompileCase("repeat_until_reads_outer").Graph.Nodes["poll"].SubGraph!.Edges, static e => e.From == e.To);
        Assert.Equal("""{"not":["${$nodes.poll.done}"]}""", Text(loop.When));

        // An each inside a group over a step outside it.
        var each = CompileCase("group_each_reads_outer").Graph.Nodes["steps[1]"].SubGraph!.Nodes["steps[1].steps[0]"];
        Assert.Equal("""$input["open.output"].items""", each.MapOver);
        Assert.Null(each.MapInputChannel);

        // A condition outside a group reads a step inside it: the group's outputs hold the last step and the step read.
        var branch = CompileCase("branch_reads_inside_group").Graph;
        Assert.Equal(["a", "b"], branch.Nodes["g"].SubGraph!.OutputNodes);
        var route = Assert.Single(branch.Edges, static e => e.From == "steps[1]" && e.CaseGroup == "choose" && !e.IsDefault);
        Assert.Equal("""{"all":[{"equals":["${$nodes.g.a.output.status}","Succeeded"]},{"gt":["${$nodes.g.b.output.total}",0]}]}""", Text(route.When));

        // Through nested groups, and with one member the outputs are the step's own.
        var nested = CompileCase("nested_group_export").Graph;
        Assert.Equal(["inner", "z"], nested.Nodes["g"].SubGraph!.OutputNodes);
        Assert.Equal(["x", "y"], nested.Nodes["g"].SubGraph!.Nodes["inner"].SubGraph!.OutputNodes);
        Assert.Contains(nested.Edges, static e => Text(e.When) == """{"all":[{"equals":["${$nodes.g.inner.x.output.status}","Succeeded"]},{"gt":["${$nodes.g.z.output.total}",0]}]}""");

        // A sibling group reads a step inside another group from its inputs.
        var sibling = CompileCase("group_reads_sibling_group").Graph.Nodes["g2"].SubGraph!;
        Assert.Contains(sibling.Edges, static e => Text(e.When) == """{"equals":["${$input[\"g1.a\"].output.status}","Succeeded"]}""");

        // The item of an each reaches the graphs nested in its group.
        Assert.Contains(
            CompileCase("group_each_inner_reads_item").Graph.Nodes["steps[1]"].MapProcessorGraph!.Nodes["steps[1]"].SubGraph!.Edges,
            static e => Text(e.When) == """{"isNotEmpty":["${$input.item.labels}"]}""");
    }

    [Fact]
    public void EveryNestedGraph_PassesGraphsValidation_WithNoRawConditionsLeftToTheRuntime()
    {
        foreach (var name in ToolGraphCompilerCases.All.Keys)
        {
            var compilation = CompileCase(name);
            Assert.All(Nodes(compilation.Graph), static node =>
            {
                Assert.Null(node.MapInputChannel);
                if (node.Config is { } config)
                    Assert.False(config.TryGetProperty("when", out _), node.Id);
            });
        }
    }

    [Fact]
    public void ALoopInAnEach_ReadsOuterStepsAndItemsThroughTheRuntime()
    {
        var compilation = ToolGraphCompilerHarness.Compile(
            """{"id":"open","call":"SearchIssues","args":{"query":"q"}},"""
            + """{"each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"},"repeat":{"until":{"gt":["${open.total}",1]},"max":2}}""");
        Assert.NotNull(compilation.Graph);
    }

    [Fact]
    public void ASkippedBranchStep_IsAnEdgeSource_SoItsReaderIsSkippedWithIt()
    {
        var graph = CompileCase("choose_branch_step_read_later").Graph;
        Assert.Contains(graph.Edges, static e => e.From == "inner" && e.To == "steps[2]");
        // The branch's steps are reached only through its gate.
        Assert.Contains(graph.Edges, static e => e.From == "steps[1].choose[0]" && e.To == "inner");
        Assert.DoesNotContain(graph.Edges, static e => e.To == "inner" && e.From == "build");
    }

    [Fact]
    public void ADependencyOnTheInsideOfAGroup_WaitsForTheWholeGroup()
    {
        var graph = CompileCase("group_inner_when_reads_outer").Graph;
        Assert.Contains(graph.Edges, static e => e.From == "open" && e.To == "steps[1]");
    }

    [Fact]
    public void AnUnknownTool_IsAnInvalidOperation()
    {
        using var document = JsonDocument.Parse("""{"steps":[{"call":"Nope"}]}""");
        Assert.Throws<InvalidOperationException>(() => ToolGraphCompiler.Compile(document.RootElement, ToolGraphCompilerCatalog.Instance));
    }
}
