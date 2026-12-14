using System.Collections.Concurrent;
using FluentAssertions;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Graph.Tests.Orchestration;

/// <summary>How a node with several incoming edges decides to run: any edge (the default), or every dependency succeeded.</summary>
public class JoinModeTests
{
    private readonly ConcurrentDictionary<string, int> _runs = new();

    /// <summary>Runs, counting its calls, and returns <c>{"output": name}</c>, or fails when it is in <paramref name="failing"/>.</summary>
    private sealed class Step(string name, ConcurrentDictionary<string, int> runs, bool fails) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => name;

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            runs.AddOrUpdate(name, 1, (_, count) => count + 1);
            return Task.FromResult<NodeExecutionResult>(fails
                ? new NodeExecutionResult.Failure(new InvalidOperationException($"{name} failed"), ErrorSeverity.Fatal, false, TimeSpan.Zero)
                : NodeExecutionResult.Success.Single(new Dictionary<string, object> { ["output"] = name }, TimeSpan.Zero, new NodeExecutionMetadata()));
        }
    }

    private IServiceProvider Services(IEnumerable<string> names, params string[] failing)
    {
        var services = new ServiceCollection();
        foreach (var name in names)
            services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step(name, _runs, failing.Contains(name)));
        return services.BuildServiceProvider();
    }

    private static Task<GraphContext> RunAsync(Abstractions.Graph.Graph graph, IServiceProvider services)
    {
        var context = new GraphContext(Guid.NewGuid().ToString(), graph, services);
        return RunContextAsync(context, services);
    }

    private static async Task<GraphContext> RunContextAsync(GraphContext context, IServiceProvider services)
    {
        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);
        return context;
    }

    private static Expression False => Expression.Constant(false);

    private static GraphBuilder Nodes(params string[] names)
    {
        var builder = new GraphBuilder().WithName("join");
        foreach (var name in names)
            builder.AddHandlerNode(name, name, name);
        return builder;
    }

    private static NodeExecutionResult? Result(GraphContext context, string node) =>
        context.Channels.Contains($"node_result:{node}") ? context.Channels[$"node_result:{node}"].Get<NodeExecutionResult>() : null;

    // ===== What happens today, without a join mode =====

    [Fact]
    public async Task ByDefault_ANodeRunsWhenAnyCompletedIncomingEdgeHolds()
    {
        // a -> left (never taken), a -> right; left -> join, right -> join.
        var graph = Nodes("a", "left", "right", "join").Start("a")
            .From("a").To("left").When(False).Done()
            .From("a").To("right").Done()
            .From("left").To("join").Done()
            .From("right").To("join").Done()
            .Build();

        var context = await RunAsync(graph, Services(["a", "left", "right", "join"]));

        _runs.Should().NotContainKey("left");
        _runs["join"].Should().Be(1, "the edge from right holds, though left was skipped");
        Result(context, "left").Should().BeOfType<NodeExecutionResult.Skipped>();
    }

    [Fact]
    public async Task ByDefault_AConditionThatReadsASkippedNodesOutputStopsTheGraph()
    {
        // left is skipped; the edge right -> join reads left's output.
        var graph = Nodes("a", "left", "right", "join").Start("a")
            .From("a").To("left").When(False).Done()
            .From("a").To("right").Done()
            .From("left").To("join").Done()
            .From("right").To("join").When(Expression.Operator("equals", Expression.Path("$nodes.left.output"), Expression.Constant("left"))).Done()
            .Build();

        var run = () => RunAsync(graph, Services(["a", "left", "right", "join"]));

        (await run.Should().ThrowAsync<ExpressionException>()).Which.Code.Should().Be(ExpressionErrorCode.MissingValue);
        _runs.Should().NotContainKey("join");
    }

    [Fact]
    public async Task ByDefault_AConditionCanGuardASkippedNodesOutput()
    {
        // coalesce takes a missing path as a value, so the condition is false rather than an error.
        var guarded = Expression.Operator("equals",
            Expression.Operator("coalesce", Expression.Path("$nodes.left.output"), Expression.Constant("none")),
            Expression.Constant("none"));
        var graph = Nodes("a", "left", "right", "join").Start("a")
            .From("a").To("left").When(False).Done()
            .From("a").To("right").Done()
            .From("left").To("join").Done()
            .From("right").To("join").When(guarded).Done()
            .Build();

        await RunAsync(graph, Services(["a", "left", "right", "join"]));

        _runs["join"].Should().Be(1);
    }

    // ===== AllSucceeded =====

    private static Expression ReadsLeft => Expression.Operator("equals", Expression.Path("$nodes.left.output"), Expression.Constant("left"));

    // a -> left (when false), a -> right; left -> join, right -> join (join reads left's output); join -> tail.
    private static Abstractions.Graph.Graph UntakenBranch(NodeJoin join, NodeJoin tail = NodeJoin.Any) =>
        new GraphBuilder().WithName("join")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("left", "left", "left")
            .AddHandlerNode("right", "right", "right")
            .AddHandlerNode("join", "join", "join", node => node.WithJoin(join))
            .AddHandlerNode("tail", "tail", "tail", node => node.WithJoin(tail))
            .Start("a")
            .From("a").To("left").When(False).Done()
            .From("a").To("right").Done()
            .From("left").To("join").Done()
            .From("right").To("join").When(ReadsLeft).Done()
            .From("join").To("tail").Done()
            .Build();

    private static readonly string[] UntakenNames = ["a", "left", "right", "join", "tail"];

    [Fact]
    public async Task AllSucceeded_AnUntakenBranchSkipsTheJoin_WithoutEvaluatingItsConditions()
    {
        var context = await RunAsync(UntakenBranch(NodeJoin.AllSucceeded), Services(UntakenNames));

        _runs.Should().ContainKeys("a", "right").And.NotContainKeys("left", "join");
        var skipped = Result(context, "join").Should().BeOfType<NodeExecutionResult.Skipped>().Which;
        skipped.Reason.Should().Be(SkipReason.DependencySkipped);
        skipped.Dependency.Should().Be("left");
        context.Channels["skip_reason:join"].Get<SkipReason>().Should().Be(SkipReason.DependencySkipped);
    }

    [Fact]
    public async Task AllSucceeded_TheSkipCarriesOnToDependentsThatJoinTheSameWay()
    {
        var context = await RunAsync(UntakenBranch(NodeJoin.AllSucceeded, NodeJoin.AllSucceeded), Services(UntakenNames));

        var tail = Result(context, "tail").Should().BeOfType<NodeExecutionResult.Skipped>().Which;
        tail.Reason.Should().Be(SkipReason.DependencySkipped);
        tail.Dependency.Should().Be("join");
        _runs.Should().NotContainKey("tail");
    }

    [Fact]
    public async Task AllSucceeded_ADependentThatJoinsOnAnyIsSkippedAsBefore_ByItsOnlyEdgeNotHolding()
    {
        var context = await RunAsync(UntakenBranch(NodeJoin.AllSucceeded, NodeJoin.Any), Services(UntakenNames));

        Result(context, "tail").Should().BeOfType<NodeExecutionResult.Skipped>()
            .Which.Reason.Should().Be(SkipReason.ConditionNotMet);
    }

    [Fact]
    public async Task AllSucceeded_ADiamondRunsTheJoinOnceWhenBothSidesSucceed()
    {
        var graph = new GraphBuilder().WithName("diamond")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("left", "left", "left")
            .AddHandlerNode("right", "right", "right")
            .AddHandlerNode("join", "join", "join", node => node.JoinAllSucceeded())
            .Start("a")
            .From("a").To("left", "right").Done()
            .From("left").To("join").Done()
            .From("right").To("join").When(ReadsLeft).Done()
            .Build();

        var context = await RunAsync(graph, Services(["a", "left", "right", "join"]));

        _runs["join"].Should().Be(1);
        Result(context, "join").Should().BeOfType<NodeExecutionResult.Success>();
    }

    [Fact]
    public async Task AllSucceeded_StillNeedsAnIncomingEdgeToHold()
    {
        // Both dependencies succeed, but neither edge holds: the join is skipped as before, for its conditions.
        var graph = new GraphBuilder().WithName("diamond")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("left", "left", "left")
            .AddHandlerNode("right", "right", "right")
            .AddHandlerNode("join", "join", "join", node => node.JoinAllSucceeded())
            .Start("a")
            .From("a").To("left", "right").Done()
            .From("left").To("join").When(False).Done()
            .From("right").To("join").When(False).Done()
            .Build();

        var context = await RunAsync(graph, Services(["a", "left", "right", "join"]));

        Result(context, "join").Should().BeOfType<NodeExecutionResult.Skipped>()
            .Which.Reason.Should().Be(SkipReason.ConditionNotMet);
    }

    // a -> bad, a -> good; bad -> join, good -> join; join -> tail.
    private static Abstractions.Graph.Graph Failing(ErrorPropagationPolicy policy, NodeJoin join, UpstreamRule? upstream = null) =>
        new GraphBuilder().WithName("failing")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("bad", "bad", "bad", node => node.WithErrorPolicy(policy))
            .AddHandlerNode("good", "good", "good")
            .AddHandlerNode("join", "join", "join", node => node.WithJoin(join))
            .AddHandlerNode("tail", "tail", "tail", node => node.WithJoin(join))
            .Start("a")
            .From("a").To("bad", "good").Done()
            .AddEdge("bad", "join", edge => { if (upstream is { } rule) edge.WithUpstream(rule); })
            .AddEdge("good", "join", edge => { if (upstream is { } rule) edge.WithUpstream(rule); })
            .From("join").To("tail").Done()
            .Build();

    private static readonly string[] FailingNames = ["a", "bad", "good", "join", "tail"];

    [Fact]
    public async Task AFailedDependencyWithSkipDependents_SkipsTheJoinAndItsDependents_WithOrWithoutTheJoinMode()
    {
        foreach (var join in new[] { NodeJoin.Any, NodeJoin.AllSucceeded })
        {
            _runs.Clear();
            var context = await RunAsync(Failing(ErrorPropagationPolicy.SkipDependents(), join), Services(FailingNames, "bad"));

            _runs.Should().NotContainKeys("join", "tail");
            foreach (var node in new[] { "join", "tail" })
            {
                var skipped = Result(context, node).Should().BeOfType<NodeExecutionResult.Skipped>().Which;
                skipped.Reason.Should().Be(SkipReason.DependencyFailed);
                skipped.Dependency.Should().Be("bad");
            }
        }
    }

    [Fact]
    public async Task AFailedIsolatedDependency_RunsAnAnyJoin_ButSkipsAnAllSucceededJoin()
    {
        var any = await RunAsync(Failing(ErrorPropagationPolicy.Isolate(), NodeJoin.Any), Services(FailingNames, "bad"));
        _runs.Should().ContainKeys("join", "tail");
        Result(any, "join").Should().BeOfType<NodeExecutionResult.Success>();

        _runs.Clear();
        var all = await RunAsync(Failing(ErrorPropagationPolicy.Isolate(), NodeJoin.AllSucceeded), Services(FailingNames, "bad"));
        _runs.Should().NotContainKeys("join", "tail");
        var join = Result(all, "join").Should().BeOfType<NodeExecutionResult.Skipped>().Which;
        join.Reason.Should().Be(SkipReason.DependencyFailed);
        join.Dependency.Should().Be("bad");
        Result(all, "tail").Should().BeOfType<NodeExecutionResult.Skipped>()
            .Which.Reason.Should().Be(SkipReason.DependencySkipped);
    }

    [Theory]
    [InlineData(UpstreamRule.AllDone, true)]
    [InlineData(UpstreamRule.AllDoneOneSuccess, true)]
    [InlineData(UpstreamRule.OneSuccess, true)]
    public async Task AnUpstreamRuleOnAnIncomingEdgeTakesPrecedenceOverTheJoinMode(UpstreamRule rule, bool runs)
    {
        // bad fails (isolated); the edges into join carry an upstream rule, so the rule decides, not AllSucceeded.
        var context = await RunAsync(Failing(ErrorPropagationPolicy.Isolate(), NodeJoin.AllSucceeded, rule), Services(FailingNames, "bad"));

        _runs.ContainsKey("join").Should().Be(runs);
        Result(context, "join").Should().BeOfType<NodeExecutionResult.Success>();
        // tail has no upstream rule and joins on all succeeded; join succeeded, so it runs.
        Result(context, "tail").Should().BeOfType<NodeExecutionResult.Success>();
    }

    public static TheoryData<string, UpstreamRule> FailedDependencyRules => new()
    {
        { nameof(PropagationMode.SkipDependents), UpstreamRule.AllDone },
        { nameof(PropagationMode.SkipDependents), UpstreamRule.AllDoneOneSuccess },
        { nameof(PropagationMode.SkipDependents), UpstreamRule.OneSuccess },
        { nameof(PropagationMode.Isolate), UpstreamRule.AllDone },
        { nameof(PropagationMode.Isolate), UpstreamRule.AllDoneOneSuccess },
        { nameof(PropagationMode.Isolate), UpstreamRule.OneSuccess },
    };

    [Theory]
    [MemberData(nameof(FailedDependencyRules))]
    public async Task AnUpstreamRuleCountsADependencyThatFailed_WhateverItsErrorPolicy_AndTheNodesAfterTheJoinRun(string mode, UpstreamRule rule)
    {
        // bad fails; good succeeds. The edges into join carry the rule, so they decide whether join runs; a failure
        // that join absorbed does not skip the nodes after it.
        var policy = mode == nameof(PropagationMode.SkipDependents) ? ErrorPropagationPolicy.SkipDependents() : ErrorPropagationPolicy.Isolate();
        var context = await RunAsync(Failing(policy, NodeJoin.Any, rule), Services(FailingNames, "bad"));

        context.IsNodeComplete("bad").Should().BeTrue("a failed node has finished");
        Result(context, "join").Should().BeOfType<NodeExecutionResult.Success>();
        Result(context, "tail").Should().BeOfType<NodeExecutionResult.Success>();
    }

    [Fact]
    public async Task AnAllDoneRuleWithEveryDependencyFailed_RunsTheJoin_ButAllDoneOneSuccessDoesNot()
    {
        foreach (var (policy, rule, runs) in new[]
                 {
                     (ErrorPropagationPolicy.SkipDependents(), UpstreamRule.AllDone, true),
                     (ErrorPropagationPolicy.SkipDependents(), UpstreamRule.AllDoneOneSuccess, false),
                     (ErrorPropagationPolicy.Isolate(), UpstreamRule.AllDone, true),
                     (ErrorPropagationPolicy.Isolate(), UpstreamRule.AllDoneOneSuccess, false)
                 })
        {
            _runs.Clear();
            var graph = new GraphBuilder().WithName("failing")
                .AddHandlerNode("a", "a", "a")
                .AddHandlerNode("bad", "bad", "bad", node => node.WithErrorPolicy(policy))
                .AddHandlerNode("worse", "worse", "worse", node => node.WithErrorPolicy(policy))
                .AddHandlerNode("join", "join", "join")
                .AddHandlerNode("tail", "tail", "tail")
                .Start("a")
                .From("a").To("bad", "worse").Done()
                .AddEdge("bad", "join", edge => edge.WithUpstream(rule))
                .AddEdge("worse", "join", edge => edge.WithUpstream(rule))
                .From("join").To("tail").Done()
                .Build();

            var context = await RunAsync(graph, Services(["a", "bad", "worse", "join", "tail"], "bad", "worse"));

            _runs.ContainsKey("join").Should().Be(runs, $"{policy.Mode} {rule}");
            if (runs)
            {
                Result(context, "tail").Should().BeOfType<NodeExecutionResult.Success>();
            }
            else
            {
                Result(context, "join").Should().BeOfType<NodeExecutionResult.Skipped>()
                    .Which.Reason.Should().Be(SkipReason.ConditionNotMet);
                _runs.Should().NotContainKey("tail");
            }
        }
    }

    [Fact]
    public async Task AnUpstreamRuleThatDoesNotHold_SkipsForItsCondition()
    {
        // OneSuccess with both dependencies failed: the rule does not hold, so join is skipped as a condition not met.
        var graph = new GraphBuilder().WithName("failing")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("bad", "bad", "bad", node => node.WithErrorPolicy(ErrorPropagationPolicy.Isolate()))
            .AddHandlerNode("worse", "worse", "worse", node => node.WithErrorPolicy(ErrorPropagationPolicy.Isolate()))
            .AddHandlerNode("join", "join", "join", node => node.JoinAllSucceeded())
            .Start("a")
            .From("a").To("bad", "worse").Done()
            .AddEdge("bad", "join", edge => edge.WithUpstream(UpstreamRule.OneSuccess))
            .AddEdge("worse", "join", edge => edge.WithUpstream(UpstreamRule.OneSuccess))
            .Build();

        var context = await RunAsync(graph, Services(["a", "bad", "worse", "join"], "bad", "worse"));

        Result(context, "join").Should().BeOfType<NodeExecutionResult.Skipped>()
            .Which.Reason.Should().Be(SkipReason.ConditionNotMet);
    }

    [Fact]
    public async Task AllSucceeded_WorksInsideANestedGraph()
    {
        var inner = UntakenBranch(NodeJoin.AllSucceeded, NodeJoin.AllSucceeded);
        var graph = new GraphBuilder().WithName("outer")
            .AddHandlerNode("first", "first", "first")
            .AddSubGraphNode("sub", "sub", inner)
            .AddHandlerNode("after", "after", "after", node => node.JoinAllSucceeded())
            .Start("first")
            .From("first").To("sub").Done()
            .From("sub").To("after").Done()
            .Build();

        await RunAsync(graph, Services([.. UntakenNames, "first", "after"]));

        _runs.Should().ContainKeys("first", "a", "right", "after").And.NotContainKeys("left", "join", "tail");
    }

    [Fact]
    public async Task ASubGraphNodeCanJoinOnAllSucceeded()
    {
        var inner = new GraphBuilder().WithName("inner").AddHandlerNode("inside", "inside", "inside").Start("inside").Build();
        var graph = new GraphBuilder().WithName("outer")
            .AddHandlerNode("a", "a", "a")
            .AddHandlerNode("left", "left", "left")
            .AddHandlerNode("right", "right", "right")
            .AddSubGraphNode("sub", "sub", inner, node => node.JoinAllSucceeded())
            .Start("a")
            .From("a").To("left").When(False).Done()
            .From("a").To("right").Done()
            .From("left").To("sub").Done()
            .From("right").To("sub").Done()
            .Build();

        var context = await RunAsync(graph, Services(["a", "left", "right", "inside"]));

        _runs.Should().NotContainKey("inside");
        Result(context, "sub").Should().BeOfType<NodeExecutionResult.Skipped>()
            .Which.Dependency.Should().Be("left");
    }

    [Fact]
    public async Task TheSkipIsReportedByEvents()
    {
        using var coordinator = new HPD.Events.Core.EventCoordinator();
        var events = new ConcurrentQueue<HPD.Events.Event>();
        using var subscription = coordinator.SubscribeAny(evt =>
        {
            events.Enqueue(evt);
            return ValueTask.CompletedTask;
        });
        var services = Services(UntakenNames);
        var context = new GraphContext(Guid.NewGuid().ToString(), UntakenBranch(NodeJoin.AllSucceeded), services) { EventCoordinator = coordinator };

        await RunContextAsync(context, services);
        await Task.Delay(50);

        var skipped = events.OfType<Abstractions.Events.NodeSkippedEvent>().Single(evt => evt.NodeId == "join");
        skipped.Code.Should().Be(SkipReason.DependencySkipped);
        skipped.Dependency.Should().Be("left");
        events.OfType<Abstractions.Events.NodeExecutionCompletedEvent>().Single(evt => evt.NodeId == "join")
            .Result.Should().BeOfType<NodeExecutionResult.Skipped>().Which.Dependency.Should().Be("left");
        events.OfType<Abstractions.Events.EdgeConditionFailedEvent>().Should().NotContain(evt => evt.ToNodeId == "join");
    }

    [Fact]
    public void TheJoinModeRoundTripsThroughConfig()
    {
        var graph = UntakenBranch(NodeJoin.AllSucceeded);
        var config = new Core.Config.GraphConfigExporter().Export(graph);
        var json = System.Text.Json.JsonSerializer.Serialize(config, Abstractions.Serialization.GraphJsonUtilities.DefaultOptions);

        json.Should().Contain("AllSucceeded");
        var reloaded = new Core.Config.GraphConfigCompiler().Compile(
            System.Text.Json.JsonSerializer.Deserialize<Abstractions.Config.GraphConfig>(json, Abstractions.Serialization.GraphJsonUtilities.DefaultOptions)!);
        reloaded.GetNode("join")!.Join.Should().Be(NodeJoin.AllSucceeded);
        reloaded.GetNode("tail")!.Join.Should().Be(NodeJoin.Any);
        graph.ComputeStructureHash().Should().NotBe(UntakenBranch(NodeJoin.Any).ComputeStructureHash());
    }
}
